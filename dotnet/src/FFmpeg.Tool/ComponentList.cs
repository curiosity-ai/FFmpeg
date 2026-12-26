using FFmpeg.Codec;
using FFmpeg.Filter;
using FFmpeg.Format;

namespace FFmpeg.Tool;

/// <summary><c>ffmpeg-net list decoders|encoders|demuxers|muxers|filters|bsfs</c>: names only, for tools/coverage.sh.</summary>
internal static class ComponentList
{
    public static int Run(ReadOnlySpan<string> args)
    {
        IEnumerable<string>? names = (args.Length == 1 ? args[0] : "") switch
        {
            "decoders" => CodecRegistry.Decoders.Select(static d => d.Name).Concat(SubtitleRegistry.Decoders.Select(static d => d.Name)),
            "encoders" => CodecRegistry.Encoders.Select(static e => e.Name).Concat(SubtitleRegistry.Encoders.Select(static e => e.Name)),
            "demuxers" => FormatRegistry.Demuxers.Select(static d => d.Name),
            "muxers" => FormatRegistry.Muxers.Select(static m => m.Name),
            "filters" => FilterRegistry.Names,
            "bsfs" => BitstreamFilters.Names,
            _ => null,
        };
        if (names is null)
        {
            Console.Error.WriteLine("usage: ffmpeg-net list decoders|encoders|demuxers|muxers|filters|bsfs");
            return 1;
        }
        foreach (string n in names.SelectMany(static n => n.Split(',')).Distinct().Order(StringComparer.Ordinal)) Console.WriteLine(n);
        return 0;
    }
}
