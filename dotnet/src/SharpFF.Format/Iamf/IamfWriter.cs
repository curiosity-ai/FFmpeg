// Port of libavformat/iamf_writer.c and iamfenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

/// <summary>Collects the content of an OBU.</summary>
internal sealed class ObuBuffer
{
    private byte[] _d = new byte[256];
    public int Length { get; private set; }
    public ReadOnlySpan<byte> Data => _d.AsSpan(0, Length);

    public void Clear() => Length = 0;

    private Span<byte> Take(int n)
    {
        if (Length + n > _d.Length) Array.Resize(ref _d, Math.Max(_d.Length * 2, Length + n));
        Length += n;
        return _d.AsSpan(Length - n, n);
    }

    public void U8(int v) => Take(1)[0] = (byte)v;
    public void U16(int v) => BinaryPrimitives.WriteInt16BigEndian(Take(2), (short)v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32BigEndian(Take(4), v);
    public void Write(ReadOnlySpan<byte> d) => d.CopyTo(Take(d.Length));

    /// <summary>ffio_write_leb.</summary>
    public void Leb(uint v)
    {
        int n = IamfContext.LebSize(v);
        var d = Take(n);
        for (int i = 0; i < n; i++) d[i] = (byte)(v >> (7 * i) & 127 | (i < n - 1 ? 128u : 0));
    }

    /// <summary>rescale_rational.</summary>
    public void Q(Rational q, int one) => U16((int)Math.Clamp(q.Den == 0 ? 0 : MathUtil.Rescale(q.Num, one, q.Den), short.MinValue, short.MaxValue));

    public void Label(string s)
    {
        Write(System.Text.Encoding.UTF8.GetBytes(s));
        U8(0);
    }
}

/// <summary>Builds descriptors from stream groups and writes OBUs.</summary>
internal sealed class IamfWriter
{
    public readonly IamfContext Context = new();
    private readonly ObuBuffer _b = new();

    /// <summary>update_extradata.</summary>
    private static byte[] ConvertExtraData(CodecId codec, byte[] x)
    {
        if (codec == CodecId.Opus)
        {
            if (x.Length != 19) throw SharpFFException.InvalidData("invalid Opus extradata");
            var r = x[8..];
            r[1] = 2; // stereo
            r.AsSpan(2, 2).Reverse();
            r.AsSpan(4, 4).Reverse();
            (r[8], r[9]) = (0, 0); // output gain
            return r;
        }
        x = [.. x];
        if (codec == CodecId.Flac)
        {
            if (x.Length < 13) throw SharpFFException.InvalidData("invalid FLAC extradata");
            IamfContext.SetBits(x, 100, 3, 1); // stereo
        }
        return x;
    }

    /// <summary>fill_codec_config; the index of the configuration.</summary>
    private uint AddConfig(MediaStream st)
    {
        var par = st.Par;
        if (par.FrameSize == 0) throw SharpFFException.InvalidArgument($"frame_size is unset for stream id {st.Id}");
        bool opus = par.CodecId == CodecId.Opus;
        var c = new IamfContext.CodecConfig
        {
            Codec = par.CodecId, Tag = par.CodecTag, SampleRate = opus ? 48000 : par.SampleRate, Samples = (uint)(opus ? MathUtil.Rescale(par.FrameSize, 48000, par.SampleRate) : par.FrameSize),
        };
        c.RollDistance = opus && c.Samples != 0 ? -(1 + 3839 / (int)c.Samples) : par.CodecId == CodecId.Aac ? -1 : 0;
        if (par.ExtraData.Length != 0) c.ExtraData = ConvertExtraData(par.CodecId, par.ExtraData);
        int old = Context.Configs.FindIndex(x => x.Id == 0 && x.Codec == c.Codec && x.Tag == c.Tag && x.Samples == c.Samples && x.RollDistance == c.RollDistance && x.SampleRate == c.SampleRate
            && x.ExtraData.AsSpan().SequenceEqual(c.ExtraData));
        if (old >= 0) return (uint)old;
        c.Id = (uint)Context.Configs.Count;
        Context.Configs.Add(c);
        return c.Id;
    }

    /// <summary>add_param_definition, when there is none with this id.</summary>
    private void AddDefinition(IamfParam p, IamfContext.Element? e)
    {
        if (Context.Parameter(p.Id) is not null) return;
        var c = e is null ? null : Context.Configs[(int)e.Config];
        if (p.Rate == 0) p.Rate = c is not null ? (uint)c.SampleRate : throw SharpFFException.InvalidArgument($"parameter_rate needed but not set for parameter_id {p.Id}");
        if (c is not null)
        {
            uint frame = (uint)MathUtil.Rescale(c.Samples, p.Rate, c.SampleRate);
            if (p.Duration == 0) p.Duration = frame;
            if (p.ConstantDuration == 0) p.ConstantDuration = frame;
        }
        Context.Definitions.Add(new(p, e, p.Duration != 0));
    }

    /// <summary>ff_iamf_add_audio_element.</summary>
    public void AddElement(StreamGroup g, List<MediaStream> streams)
    {
        if (g.StreamIndexes.Count == 0) throw SharpFFException.InvalidArgument($"Audio Element id {g.Id} has no streams");
        if (g.Children.Count != 0) throw SharpFFException.InvalidArgument($"Unsupported Stream Group entry in Audio Element id {g.Id}");
        var e = g.Element!;
        if (e.Type == 1)
        {
            if (e.Layers.Count != 1) throw SharpFFException.InvalidArgument("Invalid amount of layers for SCENE_BASED audio element. Must be 1");
            if (e.Layers[0].Layout.Order is not (ChannelOrder.Custom or ChannelOrder.Ambisonic)) throw SharpFFException.InvalidArgument("Invalid channel layout for SCENE_BASED audio element");
            foreach (int i in g.StreamIndexes) if (streams[i].Par.ChannelLayout.Channels > 1) throw SharpFFException.InvalidArgument("Invalid amount of channels in a stream for MONO mode ambisonics");
        }
        else
        {
            if (e.Layers.Count < 1) throw SharpFFException.InvalidArgument("Invalid amount of layers for CHANNEL_BASED audio element. Must be >= 1");
            for (int i = 0; i < e.Layers.Count; i++)
            {
                var l = e.Layers[i].Layout;
                ulong mask = IamfContext.Mask(l);
                if (!Array.Exists(IamfContext.Scalable, x => x.Mask == mask) && !Array.Exists(IamfContext.Expanded, x => x.Mask == mask))
                    throw SharpFFException.InvalidArgument($"Unsupported channel layout in Audio Element id {g.Id}, Layer {i}: {l.Describe()}");
                if (i == 0) continue;
                var p = e.Layers[i - 1].Layout;
                ulong old = IamfContext.Mask(p);
                if ((mask & old) != old || l.Channels <= p.Channels)
                    throw SharpFFException.InvalidArgument($"Channel layout \"{l.Describe()}\" can't follow channel layout \"{p.Describe()}\" in Scalable Audio Element id {g.Id}");
            }
        }
        if (Context.Elements.Exists(x => x.Id == (uint)g.Id)) throw SharpFFException.InvalidArgument($"Duplicated Audio Element id {g.Id}");
        var a = new IamfContext.Element((uint)g.Id, AddConfig(streams[g.StreamIndexes[0]]), e, g.StreamIndexes.Count) { Layers = new (int, int)[e.Layers.Count] };
        for (int i = 0, j = 0; i < e.Layers.Count; i++)
        {
            int channels = e.Layers[i].Layout.Channels - (i != 0 ? e.Layers[i - 1].Layout.Channels : 0);
            for (; channels > 0 && j < g.StreamIndexes.Count; j++)
            {
                var st = streams[g.StreamIndexes[j]];
                int n = st.Par.ChannelLayout.Channels;
                a.Substreams[j] = ((uint)st.Id, st.Par);
                a.Layers[i].Substreams++;
                if (n == 2) a.Layers[i].Coupled++;
                channels -= n;
            }
            if (channels != 0) throw SharpFFException.InvalidArgument($"Invalid channel count across substreams in layer {i} from an IAMF stream group");
        }
        for (int i = 0; i < a.Substreams.Length; i++)
            for (int j = i + 1; j < a.Substreams.Length; j++)
                if (a.Substreams[i].Id == a.Substreams[j].Id) throw SharpFFException.InvalidArgument($"Duplicate id {a.Substreams[i].Id} in streams {i} and {j} from an IAMF stream group");
        foreach (var p in (ReadOnlySpan<IamfParam?>)[e.Demixing, e.ReconGain])
        {
            if (p is null) continue;
            if (p.Subblocks.Length != 1) throw SharpFFException.InvalidArgument("nb_subblocks in an IAMF parameter definition is not 1");
            AddDefinition(p, a);
        }
        Context.Elements.Add(a);
    }

    /// <summary>ff_iamf_add_mix_presentation.</summary>
    public void AddMix(StreamGroup g)
    {
        if (g.StreamIndexes.Count == 0) throw SharpFFException.InvalidArgument($"Mix Presentation id {g.Id} has no streams");
        if (g.Children.Count != 0) throw SharpFFException.InvalidArgument($"Unsupported Stream Group entry in Mix Presentation id {g.Id}");
        if (Context.Mixes.Exists(x => x.Id == (uint)g.Id)) throw SharpFFException.InvalidArgument($"Duplicate Mix Presentation id {g.Id}");
        foreach (var s in g.Mix!.Submixes)
        {
            AddDefinition(s.Output ?? throw SharpFFException.InvalidArgument("output_mix_config is not present in a submix"), null);
            foreach (var e in s.Elements) AddDefinition(e.Config ?? throw SharpFFException.InvalidArgument("element_mix_config is not present for an element"), null);
        }
        Context.Mixes.Add(((uint)g.Id, g.Mix));
    }

    private void WriteObu(IOWriter io, int type)
    {
        io.WriteByte((byte)(type << 3));
        WriteLeb(io, (uint)_b.Length);
        io.Write(_b.Data);
    }

    private static void WriteLeb(IOWriter io, uint v)
    {
        int n = IamfContext.LebSize(v);
        for (int i = 0; i < n; i++) io.WriteByte((byte)(v >> (7 * i) & 127 | (i < n - 1 ? 128u : 0)));
    }

    /// <summary>ff_iamf_write_descriptors.</summary>
    public void WriteDescriptors(IOWriter io)
    {
        _b.Clear();
        _b.Write("iamf"u8);
        int profile = Context.Elements.Count > 1 ? 1 : 0;
        _b.U8(profile);
        _b.U8(profile);
        WriteObu(io, IamfContext.SequenceHeaderObu);
        foreach (var c in Context.Configs) WriteConfig(io, c);
        foreach (var e in Context.Elements) WriteElement(io, e);
        foreach (var (id, mix) in Context.Mixes) WriteMix(io, id, mix);
    }

    private void WriteConfig(IOWriter io, IamfContext.CodecConfig c)
    {
        _b.Clear();
        _b.Leb(c.Id);
        _b.U32(BinaryPrimitives.ReverseEndianness(c.Tag));
        _b.Leb(c.Samples);
        _b.U16(c.RollDistance);
        switch (c.Codec)
        {
            case CodecId.Opus: _b.Write(c.ExtraData); break;
            case CodecId.Aac: throw SharpFFException.NotSupported("AAC in IAMF is not supported");
            case CodecId.Flac:
                _b.U32(0x80000000u | (uint)c.ExtraData.Length);
                _b.Write(c.ExtraData);
                break;
            default:
                var (little, bits) = c.Codec switch
                {
                    CodecId.Pcm_s16le => (1, 16), CodecId.Pcm_s24le => (1, 24), CodecId.Pcm_s32le => (1, 32), CodecId.Pcm_s16be => (0, 16), CodecId.Pcm_s24be => (0, 24), CodecId.Pcm_s32be => (0, 32), _ => (0, 0),
                };
                if (bits == 0) break;
                _b.U8(little);
                _b.U8(bits);
                _b.U32((uint)c.SampleRate);
                break;
        }
        WriteObu(io, IamfContext.CodecConfigObu);
    }

    /// <summary>get_loudspeaker_layout.</summary>
    private static (int Layout, int Expanded) Loudspeakers(IamfLayer l)
    {
        ulong mask = IamfContext.Mask(l.Layout);
        static int Find(ChannelLayout[] t, ChannelLayout l, ulong mask) => Array.FindIndex(t, x => x == l) is >= 0 and var i ? i : Array.FindIndex(t, x => x.Mask == mask);
        int n = Find(IamfContext.Scalable, l.Layout, mask);
        return n >= 0 ? (n, -1) : (15, Find(IamfContext.Expanded, l.Layout, mask));
    }

    /// <summary>param_definition.</summary>
    private void WriteParameter(uint id)
    {
        var p = Context.Parameter(id)!.Param;
        _b.Leb(p.Id);
        _b.Leb(p.Rate);
        _b.U8(p.Duration != 0 ? 0 : 0x80);
        if (p.Duration == 0) return;
        _b.Leb(p.Duration);
        _b.Leb(p.ConstantDuration);
        if (p.ConstantDuration != 0) return;
        _b.Leb((uint)p.Subblocks.Length);
        foreach (ref var s in p.Subblocks.AsSpan()) _b.Leb(s.Duration);
    }

    private void WriteElement(IOWriter io, IamfContext.Element a)
    {
        var e = a.Info;
        var config = Context.Configs[(int)a.Config];
        _b.Clear();
        _b.Leb(a.Id);
        _b.U8(e.Type << 5);
        _b.Leb(a.Config);
        _b.Leb((uint)a.Substreams.Length);
        foreach (var (id, _) in a.Substreams) _b.Leb(id);
        bool demixing = false, recon = false;
        if (e.Type == 0)
        {
            int layout = Loudspeakers(e.Layers[0]).Layout;
            demixing = true;
            if (layout == 15)
            {
                demixing = false;
                if (e.Layers.Count > 1) throw SharpFFException.InvalidArgument($"expanded_loudspeaker_layout present when using more than one layer in Stream Group #{a.Id}");
            }
            else if (e.Layers.Count == 1 && layout is 0 or 1 or 8) demixing = false; // mono, stereo and 3.1.2
            recon = e.Layers.Count > 1 && config.Tag != Bytes.Tag("fLaC") && config.Tag != Bytes.Tag("ipcm");
            if (demixing && e.Demixing is null)
            {
                if (e.Layers.Count > 1 && Loudspeakers(e.Layers[^1]).Layout is 3 or 4 or 6 or 7) throw SharpFFException.InvalidArgument($"demixing_info needed but not set in Stream Group #{a.Id}");
                demixing = false;
            }
        }
        _b.Leb((demixing ? 1u : 0) + (recon ? 1u : 0));
        if (demixing)
        {
            _b.Leb(1);
            WriteParameter(e.Demixing!.Id);
            _b.U8((int)e.Demixing.Subblocks[0].Mode << 5);
            _b.U8((int)e.DefaultW << 4);
        }
        if (recon)
        {
            if (e.ReconGain is null) throw SharpFFException.InvalidArgument($"recon_gain_info needed but not set in Stream Group #{a.Id}");
            _b.Leb(2);
            WriteParameter(e.ReconGain.Id);
        }
        if (e.Type == 0) WriteLayers(a);
        else WriteAmbisonics(a);
        WriteObu(io, IamfContext.AudioElementObu);
    }

    private void WriteLayers(IamfContext.Element a)
    {
        var layers = a.Info.Layers;
        _b.U8(layers.Count << 5);
        for (int i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            var (layout, expanded) = Loudspeakers(l);
            _b.U8(layout << 4 | (l.OutputGainFlags != 0 ? 8 : 0) | (int)(l.Flags & 1) << 2);
            _b.U8(a.Layers[i].Substreams);
            _b.U8(a.Layers[i].Coupled);
            if (l.OutputGainFlags != 0)
            {
                _b.U8((int)l.OutputGainFlags << 2);
                _b.Q(l.OutputGain, 1 << 8);
            }
            if (expanded >= 0) _b.U8(expanded);
        }
    }

    private void WriteAmbisonics(IamfContext.Element a)
    {
        var l = a.Info.Layers[0];
        if (a.Substreams.Length != a.Layers[0].Substreams) throw SharpFFException.InvalidArgument("invalid number of substreams");
        _b.Leb((uint)l.AmbisonicsMode);
        _b.U8(l.Layout.Channels);
        _b.U8(a.Substreams.Length);
        if (l.AmbisonicsMode == 0)
        {
            for (int i = 0; i < l.Layout.Channels; i++) _b.U8(l.Layout.Order == ChannelOrder.Ambisonic ? i : l.Layout.ChannelAt(i));
            return;
        }
        if ((a.Layers[0].Coupled + a.Layers[0].Substreams) * l.Layout.Channels != l.DemixingMatrix.Length) throw SharpFFException.InvalidArgument("invalid demixing matrix");
        _b.U8(a.Layers[0].Coupled);
        foreach (var q in l.DemixingMatrix) _b.Q(q, 1 << 15);
    }

    private void WriteMix(IOWriter io, uint id, IamfMixPresentation mix)
    {
        _b.Clear();
        _b.Leb(id);
        _b.Leb((uint)mix.Annotations.Count);
        foreach (string k in mix.Annotations.Keys) _b.Label(k);
        foreach (string v in mix.Annotations.Values) _b.Label(v);
        _b.Leb((uint)mix.Submixes.Count);
        foreach (var s in mix.Submixes)
        {
            _b.Leb((uint)s.Elements.Count);
            for (int j = 0; j < s.Elements.Count; j++)
            {
                var e = s.Elements[j];
                if (!Context.Elements.Exists(x => x.Id == e.AudioElementId)) throw SharpFFException.InvalidArgument($"Audio Element id {e.AudioElementId} does not exist");
                _b.Leb(e.AudioElementId);
                if (e.Annotations.Count != mix.Annotations.Count) throw SharpFFException.InvalidArgument($"Inconsistent amount of labels in submix {j} from Mix Presentation id #{e.AudioElementId}");
                foreach (string v in e.Annotations.Values) _b.Label(v);
                _b.U8(e.HeadphonesMode << 6);
                _b.Leb(0); // rendering_config_extension_size
                WriteParameter(e.Config!.Id);
                _b.Q(e.DefaultMixGain, 1 << 8);
            }
            WriteParameter(s.Output!.Id);
            _b.Q(s.DefaultMixGain, 1 << 8);
            _b.Leb((uint)s.Layouts.Count);
            foreach (var l in s.Layouts) WriteLayout(l);
        }
        WriteObu(io, IamfContext.MixPresentationObu);
    }

    private void WriteLayout(IamfSubmixLayout l)
    {
        static bool Set(Rational q) => q.Num != 0 && q.Den != 0;
        int system = 0;
        if (l.Type == IamfSubmixLayout.Loudspeakers)
        {
            system = Array.IndexOf(IamfContext.SoundSystems, l.SoundSystem);
            if (system < 0) throw SharpFFException.InvalidArgument("Invalid Sound System value in a submix");
        }
        _b.U8(l.Type << 6 | system << 2);
        bool dialogue = Set(l.DialogueLoudness), album = Set(l.AlbumLoudness), peak = Set(l.TruePeak);
        _b.U8((peak ? 1 : 0) | (dialogue || album ? 2 : 0));
        _b.Q(l.IntegratedLoudness, 1 << 8);
        _b.Q(l.DigitalPeak, 1 << 8);
        if (peak) _b.Q(l.TruePeak, 1 << 8);
        if (!dialogue && !album) return;
        _b.U8((dialogue ? 1 : 0) + (album ? 1 : 0));
        if (dialogue)
        {
            _b.U8(1);
            _b.Q(l.DialogueLoudness, 1 << 8);
        }
        if (album)
        {
            _b.U8(2);
            _b.Q(l.AlbumLoudness, 1 << 8);
        }
    }

    /// <summary>ff_iamf_write_parameter_blocks.</summary>
    public void WriteParameterBlocks(IOWriter io, Packet pkt)
    {
        if (pkt.SideData is null) return;
        foreach (int type in (ReadOnlySpan<int>)[PacketSideDataType.IamfMixGainParam, PacketSideDataType.IamfDemixingInfoParam, PacketSideDataType.IamfReconGainInfoParam])
            if (pkt.GetSideData(type) is { } d && IamfParam.FromSideData(d) is { } p) WriteBlock(io, p);
    }

    /// <summary>write_parameter_block.</summary>
    private void WriteBlock(IOWriter io, IamfParam p)
    {
        var def = Context.Parameter(p.Id) ?? throw SharpFFException.InvalidArgument($"Non-existent Parameter Definition with ID {p.Id} referenced by a packet");
        if (p.Type != def.Param.Type) throw SharpFFException.InvalidArgument($"Inconsistent values for Parameter Definition with ID {p.Id} in a packet");
        _b.Clear();
        _b.Leb(p.Id);
        if (!def.Fixed)
        {
            _b.Leb(p.Duration);
            _b.Leb(p.ConstantDuration);
            if (p.ConstantDuration == 0) _b.Leb((uint)p.Subblocks.Length);
        }
        foreach (ref var s in p.Subblocks.AsSpan())
        {
            if (!def.Fixed && p.ConstantDuration == 0) _b.Leb(s.Duration);
            switch (p.Type)
            {
                case IamfParamType.MixGain:
                    _b.Leb(s.Animation);
                    _b.Q(s.Start, 1 << 8);
                    if (s.Animation >= 1) _b.Q(s.End, 1 << 8);
                    if (s.Animation != 2) break;
                    _b.Q(s.Control, 1 << 8);
                    _b.U8((int)Math.Clamp(s.ControlTime.Den == 0 ? 0 : MathUtil.Rescale(s.ControlTime.Num, 1 << 8, s.ControlTime.Den), 0, 255));
                    break;
                case IamfParamType.Demixing: _b.U8((int)s.Mode << 5); break;
                default:
                    if (def.Element is null) throw SharpFFException.InvalidArgument($"Invalid Parameter Definition with ID {p.Id} referenced by a packet");
                    var layers = def.Element.Info.Layers;
                    for (int j = 0; j < layers.Count; j++)
                    {
                        if ((layers[j].Flags & 1) == 0) continue;
                        var gain = s.Gain.AsSpan(j * 12, 12);
                        uint flags = 0;
                        for (int k = 0; k < 12; k++) if (gain[k] != 0) flags |= (k < 7 ? 1u : 2u) << k;
                        if (flags >> 8 != 0) flags |= 1 << 12;
                        _b.Leb(flags);
                        foreach (byte g in gain) if (g != 0) _b.U8(g);
                    }
                    break;
            }
        }
        WriteObu(io, IamfContext.ParameterBlockObu);
    }

    /// <summary>ff_iamf_write_audio_frame. A packet without data brings new extradata.</summary>
    public void WriteFrame(IOWriter io, uint id, Packet pkt, Rational timeBase)
    {
        IamfContext.CodecConfig? config = null;
        foreach (var e in Context.Elements)
            foreach (var (sub, _) in e.Substreams)
                if (sub == id) { config ??= Context.Config(e.Config); break; }
        if (config is null) throw SharpFFException.InvalidArgument($"no Audio Element has a substream with id {id}");
        if (pkt.Size == 0)
        {
            config.ExtraData = ConvertExtraData(config.Codec, pkt.GetSideData(PacketSideDataType.NewExtradata) ?? throw SharpFFException.InvalidData("empty IAMF packet"));
            return;
        }
        uint skip = 0, discard = 0;
        if (pkt.SideData is not null && pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } sd)
            (skip, discard) = (BinaryPrimitives.ReadUInt32LittleEndian(sd), BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(4)));
        if (config.Codec == CodecId.Opus)
        {
            if (skip == 0) skip = pkt.Dts < 0 ? (uint)MathUtil.Rescale(-pkt.Dts, 48000, timeBase.Den) : 0;
            discard = (uint)MathUtil.Rescale(discard, 48000, timeBase.Den);
        }
        _b.Clear();
        bool trim = skip != 0 || discard != 0;
        if (trim)
        {
            _b.Leb(discard);
            _b.Leb(skip);
        }
        if (id > 17) _b.Leb(id);
        io.WriteByte((byte)((id <= 17 ? id + IamfContext.AudioFrameId0Obu : IamfContext.AudioFrameObu) << 3 | (trim ? 2u : 0)));
        WriteLeb(io, (uint)(_b.Length + pkt.Size));
        io.Write(_b.Data);
        io.Write(pkt.Data);
    }
}

/// <summary>Raw IAMF bitstreams.</summary>
internal sealed class IamfMuxer : Muxer
{
    private static readonly CodecTag[] s_tags =
    [
        new(CodecId.Aac, Bytes.Tag("mp4a")), new(CodecId.Flac, Bytes.Tag("fLaC")), new(CodecId.Opus, Bytes.Tag("Opus")), new(CodecId.Pcm_s16le, Bytes.Tag("ipcm")), new(CodecId.Pcm_s16be, Bytes.Tag("ipcm")),
        new(CodecId.Pcm_s24le, Bytes.Tag("ipcm")), new(CodecId.Pcm_s24be, Bytes.Tag("ipcm")), new(CodecId.Pcm_s32le, Bytes.Tag("ipcm")), new(CodecId.Pcm_s32be, Bytes.Tag("ipcm")),
    ];
    private readonly IamfWriter _w = new();
    private long _start;
    private bool _update;

    internal override CodecTag[][] TagTables => [s_tags];

    public override void WriteHeader()
    {
        for (int i = 0; i < Streams.Count; i++)
        {
            var st = Streams[i];
            int t = Array.FindIndex(s_tags, x => x.Id == st.Par.CodecId);
            if (t >= 0) st.Par.CodecTag = s_tags[t].Tag;
            if (t < 0 || st.Par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument($"Unsupported codec id {CodecDescriptors.TryGet(st.Par.CodecId)?.Name}");
            if (st.Par.ChannelLayout.Channels > 2) throw SharpFFException.InvalidArgument($"Unsupported channel layout on stream #{i}");
            for (int j = 0; j < i; j++) if (Streams[j].Id == st.Id) throw SharpFFException.InvalidArgument($"Duplicated stream id {st.Id}");
        }
        AddGroups(_w, this);
        _start = IO.Position;
        _w.WriteDescriptors(IO);
    }

    internal static void AddGroups(IamfWriter w, Muxer m)
    {
        if (m.StreamGroups.Count <= 1) throw SharpFFException.InvalidArgument("There must be at least two stream groups");
        int elements = m.StreamGroups.Count(static g => g.Type == StreamGroupType.IamfAudioElement);
        if (elements is < 1 or > 2 || !m.StreamGroups.Exists(static g => g.Type == StreamGroupType.IamfMixPresentation))
            throw SharpFFException.InvalidArgument("There must be >= 1 and <= 2 IAMF_AUDIO_ELEMENT and at least one IAMF_MIX_PRESENTATION stream groups");
        foreach (var g in m.StreamGroups) if (g.Type == StreamGroupType.IamfAudioElement) w.AddElement(g, m.Streams);
        foreach (var g in m.StreamGroups) if (g.Type == StreamGroupType.IamfMixPresentation) w.AddMix(g);
    }

    public override void WritePacket(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        if (st.Id == Streams[0].Id) _w.WriteParameterBlocks(IO, pkt);
        _w.WriteFrame(IO, (uint)st.Id, pkt, st.TimeBase);
        if (pkt.Size == 0) _update = true;
    }

    public override void WriteTrailer()
    {
        if (!_update || !IO.CanSeek) return;
        long end = IO.Position;
        IO.Seek(_start);
        _w.WriteDescriptors(IO);
        IO.Seek(end);
    }
}
