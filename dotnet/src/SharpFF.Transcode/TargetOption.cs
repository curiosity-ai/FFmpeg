// Port of opt_target in fftools/ffmpeg_opt.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>-target [pal-|ntsc-|film-]vcd|svcd|dvd|dv|dv50: replaced by the options it stands for.</summary>
internal static class TargetOption
{
    public static void Expand(FileOptions o, List<InputFile> inputs)
    {
        for (int at; (at = o.Options.FindIndex(static x => x.Name == "target")) >= 0; )
        {
            string arg = o.Options[at].Value;
            o.Options.RemoveAt(at);
            int norm = arg.StartsWith("pal-") ? 0 : arg.StartsWith("ntsc-") ? 1 : arg.StartsWith("film-") ? 2 : -1;
            if (norm >= 0) arg = arg[(arg.IndexOf('-') + 1)..];
            else norm = Guess(inputs);
            if (norm < 0) throw SharpFFException.InvalidArgument("Could not determine norm (PAL/NTSC/NTSC-Film) for target. Please prefix target with \"pal-\", \"ntsc-\" or \"film-\".");
            bool pal = norm == 0;
            string rate = norm switch { 0 => "25", 1 => "30000/1001", _ => "24000/1001" }, gop = pal ? "15" : "18";
            // options of the tool take effect at this place, those of the libraries only if they are not given at all
            void Tool(string name, string value, string spec = "") => o.Options.Insert(at++, new(name, spec, value));
            void Library(string name, string value, string spec = "")
            {
                if (!o.Library.Exists(x => x.Name == name && x.Spec == spec)) o.Library.Insert(0, new(name, spec, value));
            }
            void Rates(string b, string max, string min, string buffer, string audio)
            {
                Library("g", gop);
                Library("b", b, "v");
                Library("maxrate", max, "v");
                Library("minrate", min, "v");
                Library("bufsize", buffer, "v");
                Library("b", audio, "a");
            }
            switch (arg)
            {
                case "vcd":
                    Tool("c", "mpeg1video", "v"); Tool("c", "mp2", "a"); Tool("f", "vcd"); Tool("s", pal ? "352x288" : "352x240"); Tool("r", rate);
                    Tool("ar", "44100"); Tool("ac", "2");
                    Rates("1150000", "1150000", "1150000", "327680", "224000");
                    Library("packetsize", "2324"); Library("muxrate", "1411200");
                    Tool("muxpreload", "0.44");
                    break;
                case "svcd":
                    Tool("c", "mpeg2video", "v"); Tool("c", "mp2", "a"); Tool("f", "svcd"); Tool("s", pal ? "480x576" : "480x480"); Tool("r", rate);
                    Tool("pix_fmt", "yuv420p"); Tool("ar", "44100");
                    Rates("2040000", "2516000", "0", "1835008", "224000");
                    Library("scan_offset", "1"); Library("packetsize", "2324");
                    break;
                case "dvd":
                    Tool("c", "mpeg2video", "v"); Tool("c", "ac3", "a"); Tool("f", "dvd"); Tool("s", pal ? "720x576" : "720x480"); Tool("r", rate);
                    Tool("pix_fmt", "yuv420p"); Tool("ar", "48000");
                    Rates("6000000", "9000000", "0", "1835008", "448000");
                    Library("packetsize", "2048"); Library("muxrate", "10080000");
                    break;
                case var _ when arg.StartsWith("dv"):
                    Tool("f", "dv"); Tool("s", pal ? "720x576" : "720x480"); Tool("pix_fmt", arg.StartsWith("dv50") ? "yuv422p" : pal ? "yuv420p" : "yuv411p");
                    Tool("r", rate); Tool("ar", "48000"); Tool("ac", "2");
                    break;
                default: throw SharpFFException.InvalidArgument($"Unknown target: {arg}");
            }
        }
    }

    /// <summary>The norm of the first video stream with a known time base.</summary>
    private static int Guess(List<InputFile> inputs)
    {
        foreach (var f in inputs)
            foreach (var st in f.Demuxer.Streams)
                if (st.Par.CodecType == MediaType.Video)
                    switch (st.TimeBase.Den * 1000L / st.TimeBase.Num)
                    {
                        case 25000: return 0;
                        case 29970 or 23976: return 1;
                    }
        return -1;
    }
}
