# FFmpeg → C# port

This fork ports FFmpeg to C# (.NET 11). The port is named **SharpFF** (user decision 2026-12-26): packages, projects and namespaces. The C tree is kept unmodified as the **source of truth and reference build**;
all port code lives in `dotnet/`. Progress and next steps: `todo.md`.

CI definitions are disabled on purpose (`.forgejo/**/*.yml.disabled`, `*.yaml.disabled`). Do not re-enable them.

## Hard rules

1. **No unsafe code.** `Directory.Build.props` sets `AllowUnsafeBlocks=false` and the compiler feature
   `updated-memory-safety-rules`, so `unsafe`, pointers, `Unsafe.*`, `MemoryMarshal.Cast/Read/AsBytes/GetReference/CreateSpan`,
   `Vector*.LoadUnsafe/StoreUnsafe`, `GC.AllocateUninitializedArray`, `[SkipLocalsInit]` and P/Invoke are compile errors
   (CS9362 etc.). Never override these settings, never suppress the errors, never reference a package to get around them.
   `MemoryMarshal.Cast` stays banned for now (user decision, open to revisiting). If it is the measured reason a codec misses
   the speed target, record the numbers in `todo.md` and ask the user; do not add an exception yourself.
2. **Validate against the real FFmpeg.** Every codec/format/filter needs tests that compare with the reference binary built
   from *this* tree (`dotnet/tools/build-reference.sh`). Integer codecs, demuxers, muxers, scalers: byte-identical.
   Float codecs (AAC, MP3, AC-3, Vorbis, Opus): same sample count and SNR ≥ 90 dB, max error ≤ 2^-14 full scale vs. the
   reference float decoder. Lossy audio encoders (user decision): same packet count, packet sizes and timestamps as C, and SNR against
   the source within 0.05 dB of C; byte-identical packets are not required. Exception, AAC encoder (user decision): packets
   byte-identical to C run with `-cpuflags 0`, given the same input samples, because C's own SIMD changes its output.
   In general (user decision) SIMD code may differ slightly "within acceptable margins case by case": only where C's own SIMD and
   scalar code differ too, with the measured margins (port vs. C, C vs. itself) written in `todo.md`. Never hard-code expected hashes that came from the port itself. Never weaken a comparison to
   make it pass: record the mismatch in `todo.md`.
3. **Speed: at most 1.15× the reference CPU time** (user decision 2026-12-24, was 2×) (C + hand-written asm, single thread), measured with `dotnet/tools/bench.sh`.
   Report measured numbers only.
   Always warm up first so JIT compilation is not measured: `bench.sh` (decoders) and `bench-cmd.sh` (encode, scale, filter,
   remux) do this and print `jit_ms`, which must be ~0. Never compare the wall/CPU time of a fresh `sff` process
   against C, except when start-up cost itself is the subject, and then say so.
   Both scripts first print the machine (CPU model, ISA, load) and a synthetic SIMD/memory benchmark checked against a stored
   baseline. If they warn, the VM changed or is throttled/busy: re-measure C and C# together, never compare with old numbers.
4. **No per-frame/per-block garbage.** Hot paths allocate nothing. Frames/packets come from pools; scratch buffers are
   fields or `ArrayPool`; small temporaries are `stackalloc`.
5. License: the repository contains no judgement of legal status (user decision 2026-12-26), also not in PR texts: name licences and
   notices, not what they allow, require or cover. Start each ported file with `// Port of <c file> (LGPL-2.1-or-later).` (or the licence of the C file). Code from GPL files goes
   into `SharpFF.Filter.Gpl` and nowhere else (user decision), all other packages are LGPL; `LicenceTests` checks it. Never port from x264, x265 or other GPL libraries.
6. Machine-translated code (`dotnet/tools/c2cs`, output in `CPort/Gen/*.g.cs`) stays as it is and `internal` (user decision 2026-12-24).
   Only parts that miss the speed target are rewritten by hand. Rules 1-4 apply to it as well.

## Layout

| Path | Mirrors |
|---|---|
| `dotnet/src/SharpFF.Util` | libavutil: Rational, Frame, RefBuffer, PixelFormats, ChannelLayout, Crc, Adler32, Bytes, transforms, DSP |
| `dotnet/src/SharpFF.Codec` | libavcodec: Packet, BitReader/Writer, Vlc, Parser, Decoder/Encoder, one folder per codec family |
| `dotnet/src/SharpFF.Codec.{H264,Vvc,Vp9,Aac,Ac3,Dts}` | decoders and encoders in packages of their own (user decision 2026-12-26). `SharpFF` depends on them and `CodecPackages` finds and registers them without a call. Parsers, header reading (`HeaderReader`) and what other codecs share stay in `SharpFF.Codec` |
| `dotnet/src/SharpFF.Codec.Hevc` | H.265 decoder and encoder (kvazaar), a package of its own that is not published for now (user decision); programs call `HevcCodec.Register()`. Parser and header reading stay in `SharpFF.Codec` |
| `dotnet/src/SharpFF.Format` | libavformat: IOReader/Writer, Demuxer/Muxer, one folder per container family |
| `dotnet/src/SharpFF.SwScale`, `SharpFF.SwResample`, `SharpFF.Filter` | same-named C libraries |
| `dotnet/src/SharpFF.Filter.Gpl` | the 34 filters whose C code is GPL, a package of its own; programs call `GplFilters.Register()` |
| `dotnet/src/SharpFF.Transcode` | the engine of fftools/ffmpeg as an internal library: options, inputs, outputs, sync, filters |
| `dotnet/src/SharpFF` | public fluent API and NuGet package on top of it; its README is compiled samples, keep both in step |
| `dotnet/src/SharpFF.Tool` | `sff` CLI, ffprobe subset, `bench`, `sweep` |
| `dotnet/tests/SharpFF.Tests` | xUnit v3 tests; `Reference.cs` runs the C tool |
| `dotnet/tools` | build-reference, compare, bench, fate-get, table generators |
| `dotnet/artifacts` | git-ignored: reference build, FATE samples, generated test media |

`*.g.cs` files are generated from the C libraries by `dotnet/tools/gen/generate.sh`; do not edit them by hand.

New codec/format families implement a `static partial void RegisterXxx()` of `Registration` in their own folder; the
partial methods are already declared and called in `Registration.cs`.

## Commands (run in `dotnet/`)

```bash
tools/build-reference.sh                         # once: C reference build (~5 min)
tools/build-reference-encoders.sh                # once: second reference with OpenH264, kvazaar, libvpx and LAME
tools/build-reference-lame.sh                    # once, after that: LAME without fast-math (exact output) and with it (speed)
dotnet build -c Release                          # warnings are errors
dotnet test --project tests/SharpFF.Tests -c Release
dotnet test --project tests/SharpFF.Tests -c Release -- --filter-class "*FlacTests"
tools/compare.sh FILE [-c copy] -f framecrc      # same command through C and C#, diffed
tools/bench.sh FILE v|a                          # CPU time ratio, port / C
tools/bench-cmd.sh -i IN [options] OUT          # same, for a whole command line (warmed up)
tools/perf-report.sh [regex]                     # all speed targets as a table, exit 1 if any ratio > 1.15
tools/decoder-speed.sh [regex]                   # every decoder with a FATE sample, sorted by ratio (all: ~30 min)
tools/encoder-speed.sh / filter-speed.sh [regex]  # the same for encoders and for filters with default options
tools/coverage.sh -m [decoders|filters|...]      # components of the C build the port lacks
tools/fate-get.sh h264-conformance/aud_mw_e.264  # fetch a FATE sample  (-l DIR/ lists)
```

## Performance idioms that work under the safety rules

- Load/store vectors with `Vector256.Create(span.Slice(i, 32))` / `v.CopyTo(span.Slice(i))`: one bounds check, close to memcpy.
  Or shrink the spans each iteration (`src = src[32..]`), which is slightly faster still.
- Use `Vector128/256/512` cross-platform ops first; `Avx2`/`Ssse3` intrinsics behind `IsSupported` only for instructions with
  no portable form (pmaddubsw, pmulhrsw, psadbw, pshufb), always with a working fallback.
- Reinterpret samples with `vector.AsInt16()` or `Bytes.Read/Write`; scalars with `BinaryPrimitives`.
- Slice to the exact length before a scalar loop and loop on `span.Length` so the JIT drops bounds checks. Index with
  `(uint)i < (uint)span.Length`, mask table indices (`t[x & 255]` with a 256 element span).
- Copy a `BitReader`/CABAC state struct to a local for the hot loop, then store it back, so it lives in registers.
- Constant tables: `static ReadOnlySpan<byte> T => [..]` (no allocation, no static-init check).
- Prefer `sealed` classes, `readonly struct`, `[InlineArray]`, generic specialisation over struct type parameters
  (`where T : struct, IOp`) instead of delegates/virtual calls in inner loops. Mark tiny helpers `AggressiveInlining`;
  keep cold paths `NoInlining`. Split huge methods: the JIT gives up optimising methods with too many locals.
- `System.Numerics.Tensors.TensorPrimitives` for whole-array float math (scale, add, dot product, min/max).
- C integer semantics: arithmetic is unchecked; `>>` on int is arithmetic; shift counts are masked (`x << 32 == x`).
- Recursive float filters (IIR, LPC/LTP synthesis): do the operations in exactly the order of the C code, without FMA/`MultiplyAddEstimate`.
  Streams can make them unstable, and then any different rounding grows without bound (Opus SILK went from 134 dB to 5 dB).
