// Port of ff_load_image of libavfilter/lavfutils.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Decodes the first picture of a file for the filters.</summary>
internal static class ImageFile
{
    public static Frame Load(string file)
    {
        Demuxer d;
        try { d = FormatRegistry.Open(file, null, new CodecOptions()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw SharpFFException.InvalidArgument($"Failed to open input file '{file}'"); }
        using (d)
        {
            if (d.Streams.Count == 0) throw SharpFFException.InvalidData($"no picture in {file}");
            using var dec = CodecRegistry.CreateDecoder(d.Streams[0].Par);
            var (p, f) = (new Packet(), new Frame());
            while (d.ReadFrame(p))
            {
                if (p.StreamIndex != 0) { p.Unref(); continue; }
                dec.Send(p);
                p.Unref();
                if (dec.TryReceive(f)) return f;
            }
            dec.SendEof();
            return dec.TryReceive(f) ? f : throw SharpFFException.InvalidData($"no picture in {file}");
        }
    }
}
