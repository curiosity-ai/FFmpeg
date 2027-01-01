# Port status

Legend: [x] done and validated against the reference · [~] partial (see note) · [ ] not started

## Definition of finished
`dotnet/tools/coverage.sh -m` lists the components of the C build that the port lacks. 2026-12-24: decoders 515 of 516,
encoders 177 of 177, demuxers 369 of 374, muxers 185 of 193, filters 470 of 477, bitstream filters 58 of 58; the rest is out of scope.
Finished = every component of this C build except the "out of scope" list at the end, each compared with C, and every speed target
measured with a ratio of at most 1.15 (2.0 until 2026-12-24).

## Sample sweep
`dotnet/tools/fate-sweep.sh` compares demux, decode and remux of 1666 FATE samples with C. Last run: 1663 identical, 2 with known gaps only, 1 different:
- RISE.BIK and networkBackbone: C varies between its own runs in the damaged part
- wmavoice/streaming_CBR-19K.wma: 70.8 dB; C with against without SIMD gives 71.5 dB

## Speed targets
`dotnet/tools/perf-report.sh`, `decoder-speed.sh`, `encoder-speed.sh` and `filter-speed.sh` measure them; results in `dotnet/PERFORMANCE.md` (2026-12-25).
The standard report and all encoders are within 1.15x. Above it:
- [x] HEVC clips (food, paired_fields, dv84): probing decoded the first picture, slow rotation and scaling; now 0.94-1.07x. paramchange_yuv420p_yuv420p10.hevc
  is at 1.14x, 1.15-1.19x without AVX-512 (vertical scaler)
- [ ] small: C probes AV1, FFV1, MJPEG, ProRes, H.261, H.263/FLV and APV without decoding the picture (`Decoder.ParametersOnly`), the port only HEVC and
  the translated decoders. Costs one picture per opened file
- [x] H.264 4:4:4 (spherical.mkv 0.76x) and VP8 with changing frame size (1.05x)
- [ ] h264/bbc2.sample.h264 1.18x (1.21x without AVX-512): flat profile, no easy gain left; motion compensation, then residuals and syntax
- [ ] only without AVX-512: mov/mp4-init-nonkeyframe.mp4 and hevc/dv84.mov 1.16x
- [x] VVC: 10 of 31 clips were at 1.16-1.30x, the highest is now GDR_B_2 with 1.10x (1.14x without AVX-512). Probing no longer decodes a picture, C does.
  The luma ALF uses 256 bits on all machines: with 512 bits it was faster alone, but not the whole decoder
- [x] filters: all of the 302 timed with default options are within the limit (highest: pad 1.13x)
- [ ] filter options: about 40 that were at 1.2-3.3x are below 1.15x; left is colorchannelmixer on rgb48, 1.20x (1.22x without AVX-512).
  Not timed: areverse, rubberband, bs2b, arnndn, afir, acrossover, headphone, hdcd, sofalizer, compensationdelay, owdenoise, dctdnoiz, framepack, xfade, stack
- [ ] `scale=interl=1` is not supported (clear error); `pullup` refuses pictures too small for its default borders (34x18), C goes on
- [ ] AVI written to a pipe: list sizes in the header are -1, C can still correct them inside its write buffer
- [ ] output differs from C: `deblock=block=4` on odd widths (C reads the row padding), 16-bit blend multiply, screen, softlight, exclusion and
  hardoverlay (C overflows an int)
- [ ] output differs from C (old, tiny or rare cases): gradfun on planes of about 19x17 and smaller, yuv420p -> bgr444le at 192x144, yuv420p -> rgb565/rgb555 without AVX2
- [ ] MPEG-4 with 4 threads takes 1.4-1.8x the wall time of C: the bitstream is read on one thread. Reading it in the jobs, as C does, is a redesign

## Review against the C source (2027-01-01)

- [x] all code except `Filter/Independent` compared with C in twelve areas; remaining differences and how thoroughly each part was read: `dotnet/REVIEW.md`
- [ ] read the parts that were only compared by their output: block layers of the video codecs, cores of the audio codecs, MXF demuxer, translated demuxers
- [ ] check generic options (`-level`, `-bf`, `-me_range`) also for encoders that do not use them
- [ ] MPEG-4 from AVI or MP4 copied into MPEG-TS: dts

## Foundation
- [x] CI definitions disabled, solution layout, compiler-enforced no-unsafe rules
- [x] Reference build, compare/bench/FATE scripts, xUnit harness against the C binary
- [x] Rational, Frame/Packet pools, PixelFormats, ChannelLayout, CRC/Adler, BitReader/Writer, Vlc, Golomb
- [x] framecrc/framemd5/md5/crc/null/rawvideo muxers, yuv4mpeg demuxer, `sff` CLI

## Wave 1
- [x] Lossless audio: FLAC, ALAC (decode+encode), WavPack, TTA (decode); byte-identical, 0.5-1.5x C
  - Truncated packets from MOV (and other demuxers using IO.ReadPacket) lack the CORRUPT flag
- [x] PCM and ADPCM (decode+encode), WAV/W64/RF64/AIFF/AU/CAF, raw PCM, SwResample; byte-identical, 0.3-1.6x C
  - Ported but never exercised by a real input: pcm_f16le/f24le/lxf/sga/s24daud, adpcm aica
  - An aresample output format the encoder rejects is refused; C inserts a second conversion
- [~] Transforms, AAC (LC/Main/LTP/LD/ELD/SBR/PS), MP1/2/3 decoders: within tolerance and faster than or equal to C
  - Missing: USAC MPS212 (C outputs the downmix), SSR, low-delay SBR, fixed-point mp1/mp2/aac, mp3 replaygain side data
  - al_sbr_ps_06_new looped as ADTS (corrupt PS at the joins): 78-81 dB, below the 90 dB rule; C with and without SIMD differs similarly
  - Damaged MP3/MP2 files: some damaged frames differ from C
- [x] MPEG-1/2 video, IDCT, MPEG-PS/TS (decode ratio 0.96-1.29x of the C build)
  - mpeg2_field_encoding.ts: last, truncated picture differs from C
- [x] H.264 decoder, parser, raw demuxer: 185/185 JVT conformance streams identical; 1.01-1.17x C single threaded on 8 clips (busy machine, 2026-12-25).
  Current numbers in `dotnet/PERFORMANCE.md`; only bbc2 is over 1.15. No single hot spot is left; C's `prefetcht0`, which has no safe
  equivalent in .NET, is worth 1.6-7 % of C's time on three of them (7 % on thezerotheorem). `MemoryMarshal.Cast` was not measured
  - Missing: SIMD for mixed MBAFF edges, 14-bit deblocking, chroma MC above 8 bits; 12/14-bit untested
  - Badly damaged streams: frame count matches, some damaged pictures differ (4/48 progressive 8-bit, 21/81 wider set)
- [x] image2, PNG/APNG, BMP, PNM, TGA, QOI, GIF (decode+encode), MJPEG (decode, fixed -q:v encode); 0.4-1.3x C
  - PNG encoder: same filtered data as C, compressed bytes differ (.NET zlib)
  - Differences: damaged JPEG scans, `-ignore_loop 0 -c copy` on APNG, input -r, pictures that change size mid-stream
- [x] AVI (demux+mux, OpenDML); FFV1, HuffYUV/FFVHUFF, Ut Video (decode+encode); MagicYUV, Lagarith, ZMBV, ASV1/2, CineForm (decode); byte-identical, 0.8-1.7x C
  - No samples for: FFV1 v4 PCM fallback, HuffYUV HYMT and classic v0/v1 tables
  - Differences: truncated MagicYUV slices; FFV1 grayf16 -coder 0 matches C only with -threads 1 (C is thread dependent)
- [x] MOV/MP4 (incl. fragmented), Matroska/WebM, generic demux layer: 28/28 own remuxes identical; 0.8-1.3x C against a plain C read/write loop
  - Missing: RTP hint tracks, live smooth streaming (ismv is there), TTML paragraphs in MP4
  - Demuxers allocate 110-380 B per packet
- [x] SwScale: 114,652 format conversions identical, 8 differ (gbrpNle to/from gbrapNle, where C copies half of each row); upscaling to 4K 0.84x C,
  with and without AVX-512
- [x] Audio decoders: DTS, TrueHD/MLP, WMA (all), ATRAC, AMR, G.72x, Cook, SIPR, RealAudio, Musepack, Dolby E, fixed-point AAC/AC-3/MP3 and more, with
  parsers and raw containers; encoders dca, mlp, truehd, wmav1/2, ac3_fixed, g723_1, real_144, nellymoser, aptx, sbc, s302m, dfpwm
  - No audio codec of the C build is missing. Opus and Vorbis encoders: same packet sizes and timestamps as C, SNR within 0.05 dB; mp2, tta, wavpack identical
  - Speed: ALS 1.20 (was 2.46); highest DSD and DST from SACD 1.79/1.77, aptx_hd encoder 1.64, aac_fixed SBR+PS 1.62, Opus encoder 1.58
  - Tested only with made-up files: apac, dvaudio, codec2, lc3, ace, ftr
- [x] Audio filters, audio sources, audio visualisers and the shared f_* filters: all of the C build. Byte-identical, except
  - identical to C -cpuflags 0 only (port vs default C, SNR): superequalizer 130-135 dB, afftdn 141-144, afir 136-174, aiir/firequalizer >= 118,
    surround 67 (as C against itself), sinc phase=0/100 39/25 (C differs from itself too); showwaves/showspectrum/showcqt +-1 per pixel
  - arnndn 128-147 dB (C with against without SIMD: 135-138)
  - graphmonitor counts queues differently in some graphs with splits, and before overlay and hstack
  - C defects: streamselect with 2 outputs aborts, anequalizer curves=1 fails, showcwt hangs with a padded FFT of 262144
- [x] Video filters: 470 of 477 filters in total; missing are hwupload/hwdownload/hwmap (hardware) and the buffer endpoints. Byte-identical, except
  - differs from C with SIMD about as much as C differs from itself without: uspp, fftfilt, convolve, fftdnoiz, bm3d (group=8:sigma=300: max 35, C 159),
    (fftdnoiz: +-1 in at most 18 of 3.5 M samples for blocks of 8, 16 and 32, C against itself 15; +-1 in 33 and 140 samples for blocks of 9 and 94,
    where C with and without SIMD agree),
    sobel with delta < 0, v360 16-bit bilinear near 65535. Automatic scaling without accurate_rnd: as noted for SwScale
  - C varies between runs: fieldorder=bff on frames whose buffer another thread may still hold, greyedge, pp7, elbg without seed, xstack fill=none, maskfun fill; corr and pseudocolor (4:2:0) depend on C's thread count
  - Not compared: fieldhint, fieldmatch/find_rect logs with matches, lut1d .cube/.csp, ccrepack with real captions, qp tables and motion vectors of
    real decoders, ciescope xyz12le, framepack/addroi side data, cellauto from file
  - Closest to the limit in single measurements with special options: gainmap (luma) 1.99, displace mirror 1.90; afir minp=1024 1.95
  - atempo=0.8 on a 5.1 float file differs (SNR 31 dB, same length) although all C code paths agree: a near-tie in its correlation search, where
    scaling the input by 1 +- 1e-7 makes C jump as well. Other settings are identical. Unresolved
  - yadif yuv420p14 and nv12 boxblur mismatches to be re-checked

## Wave 2
- [x] AAC-LC encoder (nmr, twoloop, fast), ADTS and LATM/LOAS, USAC frequency-domain decoding; encoder 0.6-1.1x C
  - Encoder packets are byte-identical to the C build with -cpuflags 0, which is the rule for this encoder (user decision, CLAUDE.md).
    Against C with SIMD, for the port and scalar C alike (10 encodes): sizes differ in 0-96 % of the packets, bitrate -0.33..+0.50 %,
    SNR -0.31..+0.21 dB; packet counts and timestamps are equal
  - USAC SBR/complex prediction only validated with synthetic streams; 768-sample frames not at all
- [x] Ogg (demux+mux), Vorbis, Opus, AC-3/E-AC-3 decoders: SNR >= 97 dB, 0.4-1.2x C
- [x] AC-3/E-AC-3 float encoders: same packet count, sizes and timestamps, SNR against the source within 0.02 dB of C, 0.7-1.2x C
  - Not byte-identical in general (MDCT rounding flips single mantissas; C also differs from itself with -cpuflags 0). Accepted by the
    user: see the rule for lossy audio encoders in CLAUDE.md
  - Differences on near-pure 5.1 tones (147/313 frames) are MDCT rounding only: fed with C's coefficients the packets are identical
- [x] VP7, VP8, VP9 (profiles 0-3), VP3/Theora, lossy and animated WebP decoders; 0.8-1.6x C
  - FATE vpx.mak: VP9 224/228, VP8 19/20, VP7 1/1, Theora 3/4 identical. Not verified:
    trim-preroll and superframe-bsf (need -bsf), encparams (needs venc_data), frame-threads-qps
  - VP9 scaled references with synthetic random sizes: 13/33 differ at high quantizers (suspected out-of-range IDCT input, not traced)
  - Damaged VP8 streams: frame counts match, pixels identical in only 1/8
- [x] HEVC decoder, parser, raw demuxer: 166/166 conformance streams identical; 1.0-1.2x C single threaded
  - Differences: damaged two_first_slice.mp4, last frame of loewe.ts
- [x] MPEG-4 Part 2, H.263, FLV1, MSMPEG4 v1-3, WMV1/2, ProRes (prores, prores_ks), DNxHD, DV (decode+encode); FLV, IVF; 0.6-1.5x C
- [x] `sff`: seeking and trimming, several inputs/outputs, -filter_complex, bitstream filters, autorotation, C's exit codes and defaults;
  options without an implementation are rejected
- [x] `sff probe` (ffprobe, all 7 writers). Differences left are missing decoders/parsers, HEVC alpha/LCEVC/Dolby Vision side data
  - The tool rejects these options of ffmpeg: progress, timelimit, abort_on, report, dump, hex, benchmark, vstats, print_graphs, stats_enc/mux files, presets,
    readrate/re, isync, rc_override, apad, canvas_size, stereo3d/mastering_display/content_light, sdp_file, hardware
  - Damaged input: h264-slices.h264 and mpeg4-h263p.h263 differ for some seeds; -err_detect ignore_err for h263, msmpeg4v2, flv1
  - All 270 formats of C, float and half float, Bayer and XYZ included. 93778 format pairs identical, 4294 differ: mono padding bits; last pixel or chroma
    sample at odd widths (rgb4/bgr4, packed 4:2:2, y210/y212, p010/p016, yuyv/nv24 to yuv420p); Bayer at odd widths; gbrpXX to gbrapXX (C copies half
    of each row). yuvj sources are not verified
  - Scaling without accurate_rnd (C's default) is byte-identical to C -cpuflags 0; against C with SIMD the maximum difference is 1, as for C
    itself (420 to rgb24: identical to C with SIMD, C itself differs by 3)
  - Float decoders to s16: maximum difference 1, on up to 0.065% of samples; C against itself 1, up to 0.063%
- [x] Encoders: MPEG-1/2/4, H.261/263, FLV, MSMPEG4 v2/v3, WMV1/2, RV10/20, SpeedHQ, MJPEG/AMV/LJPEG, DNxHD/HR, DV, Snow, SVQ1; Snow decoder;
  MPEG program stream muxers. Byte-identical packets with equal thread counts
  - C encodes these with slice threads by default, which changes the bitstream; the port always uses one: pass -threads 1 to C to compare
  - h263p at custom sizes with aspect ratio terms above 255: C writes a corrupt header, the port a valid one (deliberate difference)
  - ljpeg 4:2:2 at sizes that are no multiple of the block: C codes memory outside the picture
  - dnxhd with -trellis: not supported; C crashes
- [~] VC-1/WMV3, MSS1/2, RV10-60, VP4/5/6, SVQ1/3, H.261, IPU, CAVS, VVC, APV decoders; EVC, AV1 (Annex B, OBU) containers and parsers:
  all 90 samples are identical that C can decode
  - VVC speed (2026-12-25, repeated clips, quiet machine): 0.56-1.15x on the conformance clips where C needs at least 50 ms, except GDR_B_2 1.19x
    and, without AVX-512, FIELD_A_4 1.16x. No single hot spot is left: more needs reworked inter prediction and coding unit code.
  H.274 film grain (H.264, HEVC, VVC), HEVC alpha, MV-HEVC and -view_ids done
  - Error concealment done; damaged files differ only where C varies itself. vc1image/wmv3image untested (no samples); several AOM film grain sets in one message are decoded, where C fails with ENOMEM (bug in side_data.c)
  - AV1 decoding is out of scope: C has no software decoder in this build either
  - av1: C itself only decodes with hardware
- [x] Containers: ASF, WTV, RealMedia, MXF, GXF, NUT, NSV, HLS, DASH, Smooth Streaming, HDS, segment, tee, fifo, concat, spdif, SWF, AVIF/HEIF, CENC and
  about 100 small ones, mostly translated from the C source by `tools/c2cs`
  - Compared with synthesised files where no sample exists (SyntheticContainerTests, MoreContainerTests). Untested: vividas, HLS live reload, uncodedframecrc
  - Bitstream filters: 58 of 58. IAMF, -stream_group, HEIF/AVIF grids, LCEVC merging, cbcs/AV1/VP9 encryption, HLS SAMPLE-AES, HDR10+/Dolby Vision side
    data, MPEG-4 studio profile done
  - Stream copy: at most 1.09x over the container pairs measured. [ ] vvc_metadata allocates 23 KB per packet when every picture repeats the SPS
  - Deliberate difference: with -threads 1, C's mpeg2video can fail with "stuffing too large" at high constant bit rates because its output buffer is
    small then; with more threads (the default) it works. The port always works, with the same bytes
  - Smooth Streaming with -b:a 0 equals C -cpuflags 0
- [x] Older desktop, professional and game formats: 235 decoders, 29 encoders and their containers, mostly machine-translated (`tools/c2cs`)
  - All image formats and small video encoders too. Checked with generated streams (SyntheticTests) where no sample exists
  - Codecs without samples are compared with generated streams (tools/gen/synthetic.py, GeneratedStreamTests, SyntheticTests): made-up payloads, no
    recordings. Not covered: AGM6, xpm with 4 characters per pixel, mono ima_magix (C does not support it); sga LZSS by hand only
  - Other compressed bytes than C (.NET's deflate), identical pictures: png, apng, zlib, flashsv, flashsv2, pdv, zmbv, exr zip, tiff deflate
  - C differs from itself: VC-2 above 8 bit with slices not a multiple of 4 wide (SSE4 against scalar, port = scalar); vmix (port = SIMD);
    RISE.BIK, networkBackbone, 4xm/version2, meetsquid vary between runs
  - Garbage per frame: exr 9 KB and tiff 11 KB, mostly the metadata text of each picture; tdsc 45 KB in a clip of 41 frames whose tiles change size
    (pools still filling). `BENCH_ALLOC=1 sff bench` lists the allocated types
- [x] Threads (-threads N, -thread_type frame|slice; default 1): H.264, HEVC, VP8, VP9 (frame), HEVC WPP/tiles, H.264 slices, FFV1, ProRes, DNxHD, DV,
  HuffYUV, UtVideo, MagicYUV, Lagarith, PNG, TIFF. Same output as C on undamaged streams with 1 and 4 threads
  - Damaged streams can differ between 1 and N threads, as in C
  - Also VVC (entry points, WPP, CTU rows), MPEG-1/2 slices, VP9 slices, MPEG-4 frames, MJPEG, APV, WebP and other intra-only decoders
  - Not threaded though C is: RV30/40/60, VP3/Theora, VP6, CFHD, Mimic
  - Wall time against C with 4 threads: see PERFORMANCE.md: 0.65x (H.264) to 1.14x (VVC), MPEG-4 1.81x
  - Damaged CVPA1 (H.264): as C -cpuflags 0; C's SSE2 deblocking differs from its own scalar code
- [x] Subtitles: ASS, SRT, WebVTT, mov_text, SCC/closed captions, TTML and 11 older text formats; DVD, DVB, PGS and XSUB bitmaps; byte-identical
  - Missing: MCC, tedcaptions, teletext, ARIB; -max_error_rate in the tool (C exits 69); captions from video via lavfi
  - Deliberate size limits on damaged DVD/DVB subtitles that C does not have
- [x] Monkey's Audio (3.80-3.99): 19/19 FATE samples identical, 1.0-1.3x C
  - Untested: 8-bit. Allocates 4 KB per frame or more, not traced

## Fluent API (`SharpFF`)
- [x] Jobs, filter graphs, probe, frames/samples/streams in and out, recipes. Each fluent job is compared with C run with its `ToArguments()`
- [x] `Run`, `RunAsync`, `Probe` and `ProbeAsync` with cancellation everywhere: buffer reads and writes (`IOCancellation`), decoded frames, encoded packets, trailers, faststart. Streams of the
  program are used through their asynchronous methods (`CallerStream`); a read that ignores its token can only be cancelled when it returns.
  The engine itself is synchronous, the asynchronous methods give it a thread of its own (`Work`)
- [x] MP4/MOV with the index at the end from an input that cannot seek: a clear error in the fluent API (`Demuxer.DataIsBehind`; the tool reads it as empty, as C
  does), and `InputOptions.Buffered` and `Media.Buffer` copy such inputs to memory or a temporary file
  - As in C, files up to about 64 KB work without it, because the reader keeps their start
- [ ] `mpeg4/demo.m4v` from a pipe: packet durations and times differ from C (from a file they are the same)
- HEVC is in `SharpFF.Codec.Hevc` (`IsPackable=false`, user decision 2026-12-26: not published for now). The fluent package does not need it; without it, or when it
  is blocked, `HeaderReader` finds the stream parameters, so HEVC files can be probed and copied with the same output as C
- H.264, VVC, VP9, AAC, AC-3/E-AC-3 and DTS are packages of their own (user decision 2026-12-26). `SharpFF` depends on them, and `CodecPackages` registers those that are
  there. Without one, files are probed with its `HeaderReader` and copied as by C. Known differences then: AAC whose channels are in a program configuration element (no
  layout found), SBR in ADTS that only the coded frames tell (half the sample rate), the height channels of DTS:X, H.264 `FM1_BT_B` and `test-4867.flv` (Matroska output)
- `SharpFF.Codec.Hevc/LICENSE`: the licences of the ported code (LGPL, BSD for kvazaar) plus a notice about third-party patents, modelled on that of Openize.HEIC,
  with its indemnity clause (user decision 2026-12-26)
- The tool is named `sff`, not `sharpff`: file and assembly names that differ from `SharpFF.dll` only in case clash
- Not published to NuGet. LGPL-2.1-or-later; the GPL filters are in SharpFF.Filter.Gpl, which it does not need
- configure builds nine LGPL decoders (AHX, some ADPCM) only with --enable-gpl because some developers prefer it. Their files say LGPL, so they stay in SharpFF.Codec
- `amix`: when one input ends before another that is delayed, the gain ramp has other steps than in C (4e-4 at most in the case measured).
  The port hands over the rest of the longer input at once, and C fades per block that has arrived

## Encoders of external libraries (user request 2026-12-24)
Libraries that are not GPL, ported together with the wrappers in libavcodec, byte-identical to `artifacts/reference-encoders/ffmpeg`:
- [x] H.264: OpenH264 2.6.0 (BSD-2-Clause), as `libopenh264`: byte-identical with `-threads 1` (C is not deterministic with several threads and slices); 0.88-1.12 times the time of C
- [x] MP3: LAME 3.100 (LGPL-2.0-or-later), as `libmp3lame`: byte-identical to `artifacts/reference-lame/plain/ffmpeg` (LAME without SSE and fast-math).
  LAME built with -ffast-math differs from that by up to 0.033 dB. 0.83-1.01 times the time of `reference-lame/fast` on a busy machine. The LAME in
  `reference-encoders` is built without optimisation, so do not compare speed with it
- [x] H.265: kvazaar 2.3.2 (BSD-3-Clause), as `libkvazaar`: byte-identical (C with `threads=0` where its threads make it unrepeatable: oba, and lambda with `open-gop=0`); 0.85-1.01 times the time of C
- [x] Translated codecs and containers check the allowed range of their private options, like C
- [x] `-color_primaries`, `-color_trc`, `-colorspace`, `-color_range`, `-chroma_sample_location` for inputs and outputs
- [x] VP8 and VP9: libvpx 1.15.0 (BSD-3-Clause), as `libvpx` and `libvpx-vp9`: byte-identical, one and two passes, 8/10/12 bit
  - [ ] speed, accepted as it is for now (user decision 2026-12-25: no further work without an easy improvement); small samples, busy machine: VP8 1.01-1.11 times the time of C (first pass alone 1.21-1.26, both passes about 1.04);
    VP9 8 bit good 1.16-1.21, realtime 5 1.06, realtime 8 1.24; VP9 10 bit 1.12-1.18. The rest of VP9 8 bit is a flat profile in the scalar
    mode decision and partition search: more needs another layout of the block state
  - VP9 allocated about 1.3-2.5 KB per frame over 25 frames (VP8 none to speak of): probably the quantiser tables made on the first use of
    each quantiser index (`Vp9Encoder.Frame.cs`), which is bounded; not confirmed
  - `addroi` with VP9 realtime 5 and 6: C's SIMD and plain C builds differ (last 3 of 50 packets, sizes by 2-5 %); the port equals plain C
  - threads give the output of C with that number of threads, but the work is done on one thread
  - clear error: `-flags +psnr`, VP9 temporal layers with two passes, temporal layers with alpha
  - not comparable because C is not repeatable: VP8 realtime with `cpu-used` >= 0 (uses a timer), VP9 `-tune-content film` on sizes that are not multiples of 64

## Filters without GPL code (user request 2026-12-24)
- [x] 32 of the 34 filters of `SharpFF.Filter.Gpl` have an independent implementation in `SharpFF.Filter/Independent`; sources and margins per filter in
  `dotnet/licences/independent-filters.md`. Whoever writes them must not see the GPL code (sparse checkout without it)
- `mcdeint=mode=extra_slow` measured at 1.16 (small clip, busy machine); `signature` measures 380 regions exactly where C seems to overflow above 1920x1080
- dvd_single_frame.vob: the decoder exports quantiser side data (all 1), that of C none
- nnedi and super2xsai stay in the GPL package: only GPL sources were found for the trained weights and the algorithm
- `lutyuv` with `maxval` on 8-bit yuv444p, and automatic yuv420p to yuv411p/yuv410p conversion differ slightly from C (found on the way, not looked into)
- `CodecPolicy` / `CodecBlocklist.Block()` keep a program from decoding or encoding the formats of a list; off by default (user decision)

## Translated code
- User decision 2026-12-24: it stays translated and internal; only parts that miss the speed target are rewritten by hand
- [x] No translated type is visible outside of its assembly

## Out of scope for now
Hardware acceleration, devices, network protocols, wrappers around external libraries (libx264 ...).

## Damaged HEVC and VVC streams (found 2026-12-25)

Of 114 VP7/8/9, HEVC and VVC files with byte errors or cut short, decoded with one thread: 62 identical to C, 5 identical to C without SIMD, 29 where C's
own output changes between runs, with uninitialised memory or without SIMD, and 18 (HEVC and VVC, 8 of them only cut short) where C is repeatable and the
port differs. No crash or hang.

- [x] 15 of the 18 fixed: order of tasks after an error and reading past the end of the slice (VVC), headers reading past the end and motion data of
  missing references (HEVC). For the other 3 C has no fixed result either: 12 runs gave 3 different ones, the pictures show old buffer content.
- 36 newly damaged HEVC and VVC files afterwards: 31 identical (1 of them to C without SIMD), 4 where C is not repeatable, 1 differs
- [x] that one: `vvc-conformance/TILE_A_2.bit` with an error in the first picture. C with its default threads gives other pictures in every run;
  with `-threads 1` it is repeatable, and there the port is identical (4 damaged copies, 9 frames each)
- C's output for damaged VVC depends on the number of CPUs (number of frame contexts), the port follows it. Checked with 4 CPUs; with one CPU
  cut `SUBPIC_A_3` and `SUBPIC_C_ERICSSON_1` still differ
