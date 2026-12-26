# SharpFF

Convert, cut, filter and inspect audio and video from C#. It runs on a port of FFmpeg to C# inside your process: there is no `ffmpeg`
executable to install or find, no native library and no unsafe code. SharpFF is an independent project, not made or endorsed by the FFmpeg project.

```csharp
using SharpFF;

Media.From("in.mkv").To("out.mp4").Run();
```

## Convert

```csharp
var result = await Media.From("in.mkv", i => i.Seek(TimeSpan.FromSeconds(30)).Take(TimeSpan.FromMinutes(1)))
    .To("out.mp4", o => o
        .Video(v => v.Codec(VideoCodec.Mpeg4).Quality(4).Filter(f => f.ScaleToFit(1280, 720).FadeIn(TimeSpan.FromSeconds(1))))
        .Audio(a => a.Codec(AudioCodec.Aac).Bitrate(160_000).Filter(f => f.NormalizeLoudness()))
        .Metadata("title", "My clip")
        .FastStart())
    .Overwrite()
    .OnProgress(p => Console.WriteLine($"{p.Percent:0} %"))
    .RunAsync(cancellationToken);
```

Call `To` again to write several files in one run.

`Run` blocks until the job is done, `RunAsync` does the work on a thread of its own. Both take a `CancellationToken`: cancelling it gives up
wherever the job is, also while it opens a file, waits for a stream or completes the output, and throws an `OperationCanceledException`.
Files that were begun stay, incomplete. To end early and still get a complete file, use `StopWhen(token)`.

## Ready-made jobs

They return a job, so progress, `Overwrite` and `WithOutput` work as well.

```csharp
Media.Remux("in.mkv", "out.mp4").Run();                                  // another container, nothing is encoded
Media.Trim("in.mp4", "part.mp4", start, duration).Run();                 // exact: true encodes again and cuts at the very picture
Media.Snapshot("in.mp4", "poster.png", TimeSpan.FromSeconds(5), width: 640).Run();
Media.ThumbnailSheet("in.mp4", "sheet.png", columns: 5, rows: 4).Run();
Media.Gif("in.mp4", "clip.gif", start, duration, width: 480).Run();
Media.ExtractAudio("in.mp4", "sound.wav").Run();
Media.Watermark("in.mp4", "logo.png", "out.mp4", Corner.TopRight, opacity: 0.6).Run();
Media.AddSubtitles("in.mp4", "in.srt", "out.mp4", "eng").Run();
Media.Join("all.mkv", "part1.mkv", "part2.mkv").Run();                   // same codecs, nothing is encoded
Media.Concat("all.mp4", "phone.mov", "camera.avi").Run();                // any files
Media.Slideshow("show.mp4", TimeSpan.FromSeconds(3), 1280, 720, "a.jpg", "b.png").Run();
```

Also `RemoveAudio` and `ReplaceAudio`.

## Filter graphs

Filters are values. Use one twice and the split is added for you; there are no labels to write and nothing to escape.

```csharp
using SharpFF.Filters;

Media.From("talk.mp4").And("slides.mp4").Graph(g =>
    {
        var picture = g.Video(1).Overlay(g.Video(0).Scale(320, -2), Corner.BottomRight, margin: 24);
        g.Output(picture, "full")
         .Output(picture.Scale(640, -2), "small")
         .Output(g.Audio(0), "sound");
    })
    .To("full.mp4", o => o.Map("full").Map("sound"))
    .To("small.avi", o => o.Map("small"))
    .Run();
```

A filter without a method of its own: `f.Filter("unsharp", ("lx", 5), ("la", 1.2))`, or `f.Raw("hflip,vflip")` for FFmpeg's own notation.
In the same way `Option(name, value)` sets any FFmpeg option on an input, an output or a stream.

## Pictures and samples in memory

```csharp
Media.From("in.mp4").ToFrames(frame => Analyse(frame.Time, frame.Row(0)), "bgra").Run();
Media.FromFrames(640, 480, 25, "bgra", Render()).To("out.mp4").Run();    // IEnumerable<ReadOnlyMemory<byte>>

Media.From("in.mp4").ToSamples(block => Feed(block.Samples), sampleRate: 16000, channels: 1).Run();
Media.FromSamples(48000, 2, blocks).To("out.wav").Run();
```

Frames are lent to the handler, not copied; `ToArray` and `CopyTo` keep one. Inputs and outputs can also be any `Stream`:

```csharp
await Media.From(upload).To(response, Container.Mp4, o => o.Fragmented()).RunAsync(cancellationToken);   // Fragmented: no seeking needed
```

`RunAsync` uses only the asynchronous methods of such streams, as ASP.NET Core requires for requests and responses.

Many cameras and phones write the index of an MP4 at its end, so a stream that cannot seek, such as an upload, fails with a `MediaException`.
`Buffered` solves that: it first reads such a stream to its end, into memory or, above a threshold, into a temporary file that is deleted when
the job ends. Streams that can seek are not copied.

```csharp
Media.From(upload, i => i.Buffered()).To("out.mkv").Run();                                          // up to 64 MB in memory
Media.From(upload, i => i.Buffered(memoryThreshold: 8_000_000, tempFolder: "/data/tmp")).To("out.mkv").Run();
```

## Inspect

```csharp
var info = Media.Probe("in.mp4");
Console.WriteLine($"{info.Duration} {info.Video?.Width}x{info.Video?.Height} {info.Video?.Codec} {info.Audio?.SampleRate} Hz");
```

`ProbeAsync` does the same without blocking, for files and streams. Both take a `CancellationToken`, as `Run` and `RunAsync` do.

Probing uses up a stream that cannot seek. To look at an upload first and convert it then, buffer it once:

```csharp
await using var media = await Media.BufferAsync(upload, cancellationToken: cancellationToken);   // takes the arguments of Buffered
var about = await Media.ProbeAsync(media, cancellationToken);
await Media.From(media).To("out.mkv").RunAsync(cancellationToken);
```

## Errors and logs

A job that fails throws a `MediaException` with an `Error` (`FileNotFound`, `FileExists`, `InvalidData`, `UnknownComponent` ...) and the
messages that led to it. `OnLog` gets messages while the job runs; each job has its own, also when several run at the same time.

## Patents

The licence of this package covers its code and grants no licences for patents of third parties. Checking whether your use needs any, and getting
them, is your responsibility.

To make sure that a program does not decode or encode certain formats, call this once when it starts:

```csharp
CodecBlocklist.Block();                   // everything in CodecBlocklist.Codecs
CodecBlocklist.Block("hevc", "vvc");      // or the ones you name
```

Jobs that need a blocked codec then fail with `MediaError.CodecBlocked`. Probing files and copying streams with `Copy()` still work. The same can be set in the project file:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="SharpFF.BlockListedCodecs" Value="true" />
</ItemGroup>
```

`CodecBlocklist.Codecs` is a list for convenience. That a format is or is not in it says nothing about its legal status.

## Codec packages

The decoders and encoders of H.264, VVC, VP9, AAC, AC-3/E-AC-3 and DTS are in packages of their own: `SharpFF.Codec.H264`, `.Vvc`, `.Vp9`, `.Aac`,
`.Ac3` and `.Dts`. This package brings them all and uses them without further code. To leave one out of your program:

```xml
<PackageReference Include="SharpFF.Codec.Dts" Version="..." ExcludeAssets="all" />
```

Files with such streams can still be probed and their streams copied; decoding or encoding them fails with an error that names the package.

## Good to know

- **MP4 files get MPEG-4 Part 2 video and AAC sound if you name no codec**, as in FFmpeg. For H.264 say `v.Codec(VideoCodec.H264)`: it is a port of
  OpenH264, which needs more bits than x264 for the same quality. There is no H.265 (HEVC) decoder or encoder in this package:
  such files can be probed and their streams copied, decoding them fails. `VideoCodec.Vp8` and `VideoCodec.Vp9` are a port of
  libvpx and work on one thread. There is no encoder for AV1. `Media.VideoEncoders`, `AudioEncoders`, `Decoders`, `OutputFormats` and `Filters` list what there is.
- There is no `drawtext` and no burning in of subtitles.
- `job.ToArguments()` gives the same job as arguments of the `ffmpeg` program.
- Licence: LGPL-2.1-or-later, as FFmpeg itself. Notices of other libraries whose code was ported are in the folder `licences` of the packages.
  This software is based in part on the work of the Independent JPEG Group.

## Filters under the GPL

FFmpeg has 34 filters under the GPL, among them `eq`, `hqdn3d`, `boxblur`, `cropdetect` and `stereo3d`. This package has versions of 32 of them that
were written without that code. Many give exactly the pictures of FFmpeg, some differ slightly; `licences/independent-filters.md`
says which, and what they were made from. Ports of the original code are in the package `SharpFF.Filter.Gpl`, which this one does not need. They take
the place of the others, and add `nnedi` and `super2xsai`, once you call:

```csharp
SharpFF.Filter.GplFilters.Register();
```

That package is licensed under GPL-2.0-or-later.
