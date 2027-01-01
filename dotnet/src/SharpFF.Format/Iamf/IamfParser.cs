// Port of libavformat/iamf_parse.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

/// <summary>Reads the descriptors of an IAMF stream.</summary>
internal static class IamfParser
{
    private const int MaxSubblocks = 1 << 20; // far more than a stream can use
    private const uint Opus = 0x4F707573, Mp4a = 0x6D703461, Flac = 0x664C6143, Ipcm = 0x6970636D;

    public struct Header
    {
        public int Type, Start;
        /// <summary>Of the content.</summary>
        public int Size;
        public uint Skip, Discard;
    }

    /// <summary>ff_iamf_parse_obu_header. Returns the size of the OBU, or -1.</summary>
    public static int ParseHeader(ReadOnlySpan<byte> d, out Header h)
    {
        h = default;
        if (d.Length > IamfContext.MaxHeaderSize) d = d[..IamfContext.MaxHeaderSize];
        var r = new ObuReader(d);
        int first = r.U8();
        h.Type = first >> 3;
        uint size = r.Leb();
        if (size > int.MaxValue) return -1;
        int start = r.Position;
        if ((first & 2) != 0)
        {
            h.Discard = r.Leb();
            h.Skip = r.Leb();
        }
        if ((first & 1) != 0)
        {
            uint extension = r.Leb();
            if (extension > int.MaxValue / 8 || extension > r.Left) return -1;
            r.Skip(extension);
        }
        if (r.Overrun || size + (uint)start > int.MaxValue) return -1;
        long content = size - (r.Position - start);
        if (content < 0) return -1; // C goes on with a size of 4 GiB, which no caller accepts
        h.Size = (int)content;
        h.Start = r.Position;
        return (int)size + start;
    }

    /// <summary>ff_iamfdec_read_descriptors.</summary>
    public static void ReadDescriptors(IamfContext c, IOReader io, long max)
    {
        while (true)
        {
            var head = io.Peek((int)Math.Min(IamfContext.MaxHeaderSize, max));
            if (head.IsEmpty) throw new SharpFFException(ErrorCode.EndOfFile, "IAMF descriptors without audio frames");
            int len = ParseHeader(head, out var h);
            if (len < 0) throw SharpFFException.InvalidData("Failed to read obu header");
            if (h.Size > max) return;
            if (h.Type is >= IamfContext.ParameterBlockObu and < IamfContext.SequenceHeaderObu) return;
            io.Skip(h.Start);
            if (h.Type <= IamfContext.MixPresentationObu)
            {
                var d = io.ReadBytes(h.Size);
                if (d.Length < h.Size) throw new SharpFFException(d.Length == 0 ? ErrorCode.EndOfFile : ErrorCode.InvalidData, "truncated IAMF descriptor");
                if (h.Type == IamfContext.CodecConfigObu) ParseConfig(c, d);
                else if (h.Type == IamfContext.AudioElementObu) ParseElement(c, d);
                else ParseMix(c, d);
            }
            else io.Skip(h.Size);
            max -= h.Size + h.Start;
            if (max < 0) throw SharpFFException.InvalidData("IAMF descriptors exceed their box");
            if (max == 0) return;
        }
    }

    /// <summary>codec_config_obu.</summary>
    private static void ParseConfig(IamfContext c, ReadOnlySpan<byte> d)
    {
        var r = new ObuReader(d);
        uint id = r.Leb(), codec = r.U32(), samples = r.Leb();
        int roll = r.S16();
        if (c.Configs.Exists(x => x.Id == id)) throw SharpFFException.InvalidData($"Duplicate codec_config_id {id}");
        var q = new IamfContext.CodecConfig { Id = id, Samples = samples, RollDistance = roll };
        switch (codec)
        {
            case Opus:
                q.Codec = CodecId.Opus;
                if (r.Left < 11 || roll >= 0) throw SharpFFException.InvalidData("invalid Opus configuration");
                q.ExtraData = [.. "OpusHead"u8, .. r.Take(r.Left)];
                q.SampleRate = 48000;
                break;
            case Mp4a: ParseAac(q, ref r); break;
            case Flac:
                q.Codec = CodecId.Flac;
                r.Skip(4); // METADATA_BLOCK_HEADER
                if (roll != 0 || r.Left < 34) throw SharpFFException.InvalidData("invalid FLAC configuration");
                q.ExtraData = r.Take(r.Left).ToArray();
                q.SampleRate = (q.ExtraData[10] << 16 | q.ExtraData[11] << 8 | q.ExtraData[12]) >> 4;
                break;
            case Ipcm:
                int little = r.U8(), size = r.U8() / 8 - 2;
                if (little > 1 || size is < 0 or > 2 || roll != 0) throw SharpFFException.InvalidData("invalid PCM configuration");
                q.SampleRate = (int)r.U32();
                q.Codec = (little, size) switch
                {
                    (0, 0) => CodecId.Pcm_s16be, (0, 1) => CodecId.Pcm_s24be, (0, _) => CodecId.Pcm_s32be, (_, 0) => CodecId.Pcm_s16le, (_, 1) => CodecId.Pcm_s24le, _ => CodecId.Pcm_s32le,
                };
                if (r.Left != 0) throw SharpFFException.InvalidData("invalid PCM configuration");
                break;
        }
        if (q.Codec != CodecId.None && q.SampleRate <= 0) throw SharpFFException.InvalidData("invalid sample rate");
        if (samples is 0 or > int.MaxValue || -roll > int.MaxValue / (int)samples) throw SharpFFException.InvalidData("invalid number of samples per frame");
        c.Configs.Add(q);
    }

    private static (int Tag, int Length) Descriptor(ref ObuReader r)
    {
        int tag = r.U8(), len = 0;
        for (int i = 0; i < 4; i++)
        {
            int b = r.U8();
            len = len << 7 | b & 127;
            if ((b & 128) == 0) break;
        }
        return (tag, len);
    }

    private static void ParseAac(IamfContext.CodecConfig q, ref ObuReader r)
    {
        q.Codec = CodecId.Aac;
        if (q.RollDistance >= 0 || Descriptor(ref r).Tag != 4 || r.U8() != 0x40) throw SharpFFException.InvalidData("invalid AAC configuration");
        if ((r.U8() & 0xfe) != 5 << 2) throw SharpFFException.InvalidData("invalid AAC configuration"); // audio stream, not up stream
        r.Skip(11);
        var (tag, length) = Descriptor(ref r);
        if (tag != 5 || length == 0 || length > r.Left) throw SharpFFException.InvalidData("invalid AAC configuration");
        q.ExtraData = r.Take(length).ToArray();
        if (!Mpeg4AudioConfig.TryParse(q.ExtraData, true, out var m)) throw SharpFFException.InvalidData("invalid AAC configuration");
        q.SampleRate = m.SampleRate;
    }

    /// <summary>update_extradata: sets the channels of the substream.</summary>
    private static void SetChannels(CodecParameters par, bool stereo)
    {
        par.ChannelLayout = stereo ? ChannelLayout.Stereo : ChannelLayout.Mono;
        var x = par.ExtraData;
        int channels = par.ChannelLayout.Channels;
        switch (par.CodecId)
        {
            case CodecId.Opus:
                x[9] = (byte)channels;
                x.AsSpan(10, 2).Reverse();
                x.AsSpan(12, 4).Reverse();
                x.AsSpan(16, 2).Reverse();
                break;
            case CodecId.Aac:
                int at = x[0] >> 3 == 31 ? 11 : 5, rate = (x[at >> 3] << 8 | (x.Length > (at >> 3) + 1 ? x[(at >> 3) + 1] : 0)) >> (12 - (at & 7)) & 15;
                at += rate == 15 ? 28 : 4;
                if (at + 4 > Math.Min(x.Length, 6) * 8) throw SharpFFException.InvalidData("invalid AAC configuration");
                IamfContext.SetBits(x, at, 4, channels);
                break;
            case CodecId.Flac: IamfContext.SetBits(x, 100, 3, channels - 1); break;
        }
    }

    // pairs of channels in the order of parse_coupled_substream
    private static ReadOnlySpan<byte> Pairs => [0, 1, 6, 7, 9, 10, 4, 5, 12, 14, 36, 37, 15, 17];

    private static int AddPair(int[] map, ref ulong mask, int n)
    {
        for (int i = 0; i < Pairs.Length; i += 2)
        {
            int a = Pairs[i], b = Pairs[i + 1];
            if ((mask & (1UL << a | 1UL << b)) == 0) continue;
            if (n + 2 > map.Length) throw SharpFFException.InvalidData("invalid layer");
            (map[n], map[n + 1]) = (a, b);
            mask &= ~(1UL << a | 1UL << b);
            return n + 2;
        }
        return n;
    }

    /// <summary>scalable_channel_layout_config.</summary>
    private static void ParseLayers(ref ObuReader r, IamfContext.Element e)
    {
        int count = r.U8() >> 5, k = 0;
        if (count is > 6 or 0) throw SharpFFException.InvalidData("invalid number of layers");
        e.Layers = new (int, int)[count];
        int n = 0;
        ChannelLayout previous = default;
        for (int i = 0; i < count; i++)
        {
            int b = r.U8(), loudspeakers = b >> 4, expanded = -1;
            var layer = new IamfLayer { Flags = (uint)(b >> 2 & 1) };
            e.Info.Layers.Add(layer);
            int substreams = r.U8(), coupled = r.U8();
            if (substreams == 0 || coupled > substreams || substreams + k > e.Substreams.Length) throw SharpFFException.InvalidData("invalid number of substreams");
            e.Layers[i] = (substreams, coupled);
            if ((b & 8) != 0)
            {
                layer.OutputGainFlags = (uint)r.U8() >> 2;
                layer.OutputGain = r.Q8();
            }
            if (loudspeakers == 15)
            {
                if (i != 0) throw SharpFFException.InvalidData("expanded_loudspeaker_layout set with more than one layer");
                expanded = r.U8();
            }
            ChannelLayout layout;
            ulong mask;
            if (expanded is >= 0 and < 13) mask = (layout = IamfContext.Expanded[expanded]).Mask;
            else if (loudspeakers < 10)
            {
                mask = (layout = IamfContext.Scalable[loudspeakers]).Mask;
                if (i != 0)
                {
                    ulong old = IamfContext.Mask(previous);
                    // when the first layer is mono, the second one may not have the C channel
                    if (previous.Channels == 1) n--;
                    else if ((mask & old) != old) throw SharpFFException.InvalidData("layers do not build on each other");
                    mask &= ~old;
                }
            }
            else throw SharpFFException.NotSupported("unknown loudspeaker layout");
            int channels = layout.Channels - (i != 0 ? previous.Channels : 0);
            if (i != 0 && channels <= 0 || channels != substreams + coupled) throw SharpFFException.InvalidData("invalid number of channels in a layer");
            for (int j = 0; j < substreams; j++) SetChannels(e.Substreams[k++].Par, j < coupled);

            var map = new int[layout.Channels];
            for (int j = 0; j < n; j++) map[j] = previous.ChannelAt(j);
            for (int j = 0; j < coupled; j++) n = AddPair(map, ref mask, n);
            n = AddPair(map, ref mask, n); // in case the first layer is mono
            for (int j = coupled; j < substreams; j++)
                foreach (int ch in (ReadOnlySpan<int>)[2, 3])
                {
                    if ((mask >> ch & 1) == 0) continue;
                    if (n >= map.Length) throw SharpFFException.InvalidData("invalid layer");
                    map[n++] = ch;
                    mask &= ~(1UL << ch);
                }
            if (n != layout.Channels) throw SharpFFException.InvalidData("invalid layer");
            layer.Layout = previous = IamfContext.Native(map);
        }
        if (k != e.Substreams.Length) throw SharpFFException.InvalidData("substreams without a layer");
    }

    /// <summary>ambisonics_config.</summary>
    private static void ParseAmbisonics(ref ObuReader r, IamfContext.Element e)
    {
        uint mode = r.Leb();
        if (mode > 1) throw SharpFFException.InvalidData("invalid ambisonics mode");
        int channels = r.U8(), substreams = r.U8();
        if (e.Substreams.Length != substreams || channels == 0) throw SharpFFException.InvalidData("invalid ambisonics configuration");
        int order = (int)Math.Sqrt(channels - 1);
        if ((order + 1) * (order + 1) != channels) throw SharpFFException.InvalidData("incomplete ambisonics order");
        var layer = new IamfLayer { AmbisonicsMode = (int)mode };
        e.Info.Layers.Add(layer);
        int coupled = 0;
        if (mode == 0)
        {
            var map = new int[channels];
            for (int i = 0; i < channels; i++) map[i] = r.U8() + ChannelLayout.ChanAmbisonicBase;
            layer.Layout = IamfContext.Ambisonic(map);
        }
        else
        {
            coupled = r.U8();
            layer.Layout = ChannelLayout.Ambisonic(order);
            layer.DemixingMatrix = new Rational[(substreams + coupled) * channels];
            for (int i = 0; i < layer.DemixingMatrix.Length; i++) layer.DemixingMatrix[i] = new(r.S16(), 1 << 15);
        }
        e.Layers = [(substreams, coupled)];
        for (int i = 0; i < substreams; i++) SetChannels(e.Substreams[i].Par, i < coupled);
    }

    /// <summary>The durations of a definition or a block, up to the number of subblocks.</summary>
    internal static uint Durations(ref ObuReader r, long limit, out uint duration, out uint constant, out uint total)
    {
        uint count;
        total = 0;
        duration = r.Leb();
        if (duration == 0 || duration > limit) throw SharpFFException.InvalidData("Invalid block duration in a parameter definition");
        constant = r.Leb();
        if (constant == 0) count = r.Leb();
        else
        {
            if (constant > duration) throw SharpFFException.InvalidData("Invalid block duration in a parameter definition");
            count = duration / constant;
            total = duration;
        }
        if (count > duration || constant == 0 && count > r.Left || count > MaxSubblocks) throw SharpFFException.InvalidData("Invalid duration or subblock count in a parameter definition");
        return count;
    }

    /// <summary>param_parse.</summary>
    private static IamfParam ParseParameter(IamfContext c, ref ObuReader r, IamfParamType type, IamfContext.Element? e, IamfContext.CodecConfig config)
    {
        uint id = r.Leb(), rate = r.Leb();
        var old = c.Parameter(id);
        if (rate == 0) throw SharpFFException.InvalidData("invalid parameter rate");
        bool perBlock = r.U8() >> 7 != 0;
        uint duration = 0, constant = 0, total = 0, count = 0;
        if (!perBlock) count = Durations(ref r, MathUtil.Rescale(config.Samples, config.SampleRate, rate), out duration, out constant, out total);
        var p = new IamfParam(type, (int)count) { Id = id, Rate = rate, Duration = duration, ConstantDuration = constant };
        for (int i = 0; i < p.Subblocks.Length; i++)
        {
            uint d = constant;
            if (constant == 0)
            {
                d = r.Leb();
                if (d > duration - total) throw SharpFFException.InvalidData($"Invalid subblock durations in parameter_id {id}");
                total += d;
            }
            else if (i == p.Subblocks.Length - 1) d = duration - (uint)i * constant;
            p.Subblocks[i].Duration = d;
            if (type != IamfParamType.Demixing) continue;
            p.Subblocks[i].Mode = (uint)r.U8() >> 5;
            e!.Info.DefaultW = (uint)r.U8() >> 4;
        }
        if (!perBlock && constant == 0 && total != duration) throw SharpFFException.InvalidData($"Invalid subblock durations in parameter_id {id}");
        if (old is null) c.Definitions.Add(new(p, e, !perBlock));
        else if (!old.Param.ToSideData().AsSpan().SequenceEqual(p.ToSideData())) throw SharpFFException.InvalidData($"Inconsistent parameters for parameter_id {id}");
        return p;
    }

    /// <summary>audio_element_obu.</summary>
    private static void ParseElement(IamfContext c, ReadOnlySpan<byte> d)
    {
        var r = new ObuReader(d);
        uint id = r.Leb();
        if (c.Elements.Exists(x => x.Id == id)) throw SharpFFException.InvalidData($"Duplicate audio_element_id {id}");
        int type = r.U8() >> 5;
        if (type > 1) return;
        uint configId = r.Leb();
        var config = c.Config(configId) ?? throw SharpFFException.InvalidData($"Non existent codec config id {configId} referenced in an audio element");
        if (config.Codec == CodecId.None) return;
        uint substreams = r.Leb();
        if (substreams > r.Left || substreams == 0) throw SharpFFException.InvalidData("invalid number of substreams");
        var e = new IamfContext.Element(id, configId, new() { Type = type }, (int)substreams);
        for (int i = 0; i < e.Substreams.Length; i++)
        {
            uint sub = r.Leb();
            e.Substreams[i] = (sub, new()
            {
                CodecType = MediaType.Audio, CodecId = config.Codec, FrameSize = (int)config.Samples, SampleRate = config.SampleRate, SeekPreroll = -config.RollDistance * (int)config.Samples,
                ExtraData = config.ExtraData.Length == 0 ? [] : [.. config.ExtraData],
            });
        }
        uint parameters = r.Leb();
        if (parameters > (type == 0 ? 2u : 0)) throw SharpFFException.InvalidData($"Audio Element parameter count {parameters} is invalid");
        for (uint i = 0; i < parameters; i++)
        {
            uint kind = r.Leb();
            if (kind == 0 || kind == 1 && e.Info.Demixing is not null || kind == 2 && e.Info.ReconGain is not null) throw SharpFFException.InvalidData("invalid parameter of an audio element");
            if (kind == 1) e.Info.Demixing = ParseParameter(c, ref r, IamfParamType.Demixing, e, config);
            else if (kind == 2) e.Info.ReconGain = ParseParameter(c, ref r, IamfParamType.ReconGain, e, config);
            else r.Skip(r.Leb());
        }
        if (type == 0) ParseLayers(ref r, e);
        else ParseAmbisonics(ref r, e);
        c.Elements.Add(e);
    }

    /// <summary>mix_presentation_obu.</summary>
    private static void ParseMix(IamfContext c, ReadOnlySpan<byte> d)
    {
        var r = new ObuReader(d);
        uint id = r.Leb();
        if (c.Mixes.Exists(x => x.Id == id)) throw SharpFFException.InvalidData($"Duplicate mix_presentation_id {id}");
        var mix = new IamfMixPresentation();
        uint count = r.Leb();
        if (count > r.Left) throw SharpFFException.InvalidData("invalid number of labels");
        var languages = new string[count];
        foreach (ref string l in languages.AsSpan()) l = r.Label();
        foreach (string l in languages) mix.Annotations.TryAdd(l, r.Label());
        uint submixes = r.Leb();
        if (submixes == 0) throw SharpFFException.InvalidData($"Mix presentation {id} has no submixes");
        IamfContext.CodecConfig? longest = null;
        for (uint i = 0; i < submixes; i++)
        {
            var sub = new IamfSubmix();
            mix.Submixes.Add(sub);
            uint elements = r.Leb();
            if (elements == 0) throw SharpFFException.InvalidData($"Submix {i} from Mix presentation {id} has no audio elements");
            for (uint j = 0; j < elements; j++)
            {
                var s = new IamfSubmixElement { AudioElementId = r.Leb() };
                sub.Elements.Add(s);
                var e = c.Elements.Find(x => x.Id == s.AudioElementId) ?? throw SharpFFException.InvalidData($"Invalid Audio Element with id {s.AudioElementId} referenced by Mix Parameters {id}");
                var config = c.Config(e.Config)!;
                foreach (string l in languages) s.Annotations.TryAdd(l, r.Label());
                s.HeadphonesMode = r.U8() >> 6;
                r.Skip(r.Leb()); // rendering_config_extension
                s.Config = ParseParameter(c, ref r, IamfParamType.MixGain, e, config);
                s.DefaultMixGain = r.Q8();
                if (longest is null || config.Samples > MathUtil.Rescale(longest.Samples, longest.SampleRate, config.SampleRate)) longest = config;
            }
            sub.Output = ParseParameter(c, ref r, IamfParamType.MixGain, null, longest!);
            sub.DefaultMixGain = r.Q8();
            uint layouts = r.Leb();
            for (uint j = 0; j < layouts; j++)
            {
                int b = r.U8(), type = b >> 6;
                if (type < IamfSubmixLayout.Loudspeakers) throw SharpFFException.InvalidData($"Invalid Layout type {type} in a submix from Mix Presentation {id}");
                var l = new IamfSubmixLayout { Type = type };
                sub.Layouts.Add(l);
                int system = b >> 2 & 15;
                if (type == IamfSubmixLayout.Loudspeakers && system >= IamfContext.SoundSystems.Length) throw SharpFFException.InvalidData("invalid sound system");
                l.SoundSystem = type == IamfSubmixLayout.Loudspeakers ? IamfContext.SoundSystems[system] : IamfContext.Scalable[9];
                int info = r.U8();
                l.IntegratedLoudness = r.Q8();
                l.DigitalPeak = r.Q8();
                if ((info & 1) != 0) l.TruePeak = r.Q8();
                if ((info & 2) != 0)
                    for (int k = r.U8(); k > 0; k--)
                    {
                        int anchor = r.U8();
                        var loudness = r.Q8();
                        if (anchor == 1) l.DialogueLoudness = loudness;
                        else if (anchor <= 2) l.AlbumLoudness = loudness;
                    }
                if ((info & 0xfc) != 0) r.Skip(r.Leb());
            }
        }
        c.Mixes.Add((id, mix));
    }
}
