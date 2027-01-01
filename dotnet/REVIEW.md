# Review of the port against the C source

Done 2026-12-31 to 2027-01-01 in twelve areas, by reading the C# code next to the C file and by running both programs on options, sizes,
formats, damaged and cut-off files that the other tests do not reach. Every difference found was fixed with a test that compares with C, or is listed here.
`SharpFF.Filter/Independent` is not part of it: those filters are written without the C source.

## What still differs

Open points that were known before are in `todo.md`.

### Refused with a clear error, C does it
- Tool: loopback `-dec`, `-dump_attachment`, `-isync`, `-find_stream_info`, `-hwaccel*`, `-apply_cropping` other than all, `-canvas_size`, `-recast_media`,
  `-progress`, `-vstats`, `-benchmark`, `-timelimit`, `-print_graphs*`, `-reinit_opts`, `-fix_sub_duration_heartbeat`, `-sdp_file`, `-debug`, `-dumpgraph`.
- Library options: `-max_pixels`, `-codec_whitelist`, `-format_whitelist`, `-rtbufsize`, `-use_wallclock_as_timestamps`, `-correct_ts_overflow`, `-skip_initial_bytes`,
  `-formatprobesize`, `-max_probe_packets`, `-chunk_duration`, `-chunk_size`, `-audio_preload`, `-avioflags`, mov `-enable_drefs`, `-use_absolute_path`, `-activation_bytes`.
- Decoders: `-lowres`; `-skip_frame`, `-skip_loop_filter`, `-skip_idct` for H.264, HEVC, AV1, VP8 and VP3; H.264 `enable_er`, `is_avc`, `nal_length_size`.
- Encoders: two passes for FFV1 and HuffYUV, DNxHD 8 bit `-trellis`, Snow chroma comparison outside 4:2:0 and with 4MV, DV `-ildctcmp satd`; libvpx `+psnr`,
  temporal layers with alpha or (VP9) in two passes.
- Filters `drawtext`, `subtitles`, `ass`; `-sws_backends` other than auto, stable, legacy; vif on pictures below 9x9. Everything that needs the network.

### Accepted or ignored, C refuses or warns
- Generic options that the encoder does not read are not checked (`-level foo`, `-bf foo`, `-me_range foo`, `-rc_override x`, `-dc 20`, `-filter_threads x`, `-ar -1`).
- `-flags2 chunks` for H.264 and `-bug`, `-lowres` for DV and Media 100, `hls_vtt_options` and the HTTP options of HLS have no effect and no message.
- Read-only filter options can be set; `aresample=44100:48000` is accepted; small MP4 files with the index at the end are read from a pipe.

### Other results
- VP9 with scaled references: 6 of 176 generated clips equal neither the SIMD nor the scalar version of C. Truncated VP8 pictures with 4 threads.
- VVC: consecutive damaged pictures of APSLMCS_D and ACT_A.
- E-AC-3 encoder above 1 Mb/s: last mantissa bits; wmav1 encoder at 192 kb/s: 2 packets.
- MPEG-4 copied into a transport stream: C writes the previous pts as dts, the port the pts. `-fs` with mp4/mov cuts at another packet.
- mp4/mov header of alac, ac3 and pcm_s16be streams: one byte (39), cause unknown.
- FLV written to a pipe: keyframe index; AVI: GAB2 title, unusual IDIT dates; Matroska: descriptor of E-AC-3 with AC-3 core; Ogg vendor string; APE, NSV, MXF, WTV, OMA: some exit codes.
- PNG, APNG, zlib, FlashSV, ZMBV, PDV encoders: other bytes, same pictures (.NET deflate).
- Scaler: gbrp <-> gbrap with more than 8 bits, odd widths of p010 and yuyv, mono padding; `-colorspace bt709 -color_range pc` on yuv420p 98x98 (the SIMD and the scalar version of C differ there as well).
- `apsyclip` with the command `adaptive`; 5th digit of the flux of `aspectralstats`.
- `has_b_frames` and exported fields of a few damaged or cut-off files; header lines and exit codes of some decoders on random data.
- Fluent `Attach` counts `metadata:s:t:N` from 0, which is wrong if attachments are also mapped from an input.
- A Musepack file of a few bytes that claims 2^26 frames takes 2.7 GB (C reserves the addresses only).

### C has no defined or repeatable result, or crashes
Not followed: undecoded areas of H.264 pictures, `rotate=c=none`, `unsharp` on tiny pictures, `colorlevels` automatic maximum, `detelecine`, sources with random seeds,
`pp7` without `qp` on sizes that are no multiple of 8, `mcdeint` on sizes that are no multiple of 16, `hysteresis`, `displace`, `remap`, `ssim360` without a second picture, `equalizer` commands on a
bypassed filter, `-f vcd -packetsize 20`, Kvazaar with some low-delay GOPs, VP9 `temporal_id` above 4, MP3onMP4 with misaligned frames, decoders that read outside their data.

### Translator
Running `tools/c2cs` again gives 533 of the 682 committed files exactly. The other 149 differ in generated names, the order of constants and text without effect (the result builds
and passes the tests). They stay as they are until there is a reason to regenerate all.

## How thoroughly the code was compared

"Read" means the whole file next to its C source. What is not listed as read was only compared by its output.

| Area | Read | Partly read | Only compared by output |
|---|---|---|---|
| H.264, HEVC | parsers, parameter sets, SEI, references, error resilience, mp4toannexb, extradata | slices, H264 and HEVC decoder, HEVC CABAC | CAVLC, macroblocks, motion vectors, prediction, loop filters, DSP, film grain |
| VVC, VP3-VP9, WebP, AV1 parser | VP9 decoder except prediction, VP3-VP8, WebP, parsers, VVC syntax, parameter sets, references, threads | VVC coding tree, residuals, inter, intra, filters | VP9 intra, motion compensation and part of the transforms, VP8 DSP, bitstream filters |
| Main audio codecs | AAC (layout, elements, LATM), WMA Pro and Lossless, MP3onMP4, Opus parser | WMA, MLP/TrueHD, AC-3 encoder, DTS parser | SBR, PS, USAC, AC-3, DTS, Opus, Vorbis and MP1-3 cores |
| MPEG-4, VC-1 and other video | parsers, VC-1 and H.263 picture level, MJPEG headers | MPEG-1/2, rate control, motion estimation, encoder, ProRes, Snow | macroblock and transform layers, CAVS, Dirac, Indeo, CFHD, RealVideo, DV, DNxHD |
| Lossless, images, game formats | TIFF, PNG, ALAC, TTA, TAK, BMP, MSRLE, FIC, Canopus HQ, CDXL, DVD subtitles | FFV1, FLAC, HuffYUV encoders, WavPack, CFHD, captions, G.723.1, G.729 | FFV1 decoder, APE, DST, Lagarith, MagicYUV, Ut Video, GIF, OpenEXR, SVQ, Bink, Smacker, ADPCM, most subtitles |
| Main containers | MP4 fragments, index and packets, MPEG-TS, MP3, PCM demuxers, interleaving, stream analysis, seeking | rest of MP4, MPEG-PS and TS muxers, ID3, WAV | |
| HLS, Matroska, Ogg and others | HLS, DASH, segment, tee, FIFO, Ogg, AVI, FLV, WAV muxers, Matroska, AVI, FLV demuxers | HLS, concat, Ogg demuxers, Matroska muxer | PES part of the TS demuxer, PS muxer |
| Other containers | NUT, ASF, WTV, IAMF, CAF, GXF, RM, AIFF, AU, IVF, text subtitles | DV, MXF muxer, SWF, OMA, RM, APE, Y4M | MXF demuxer, SPDIF, about 25 translated demuxers |
| Scaler, video filters | filter core, scaler, geometry, drawing, curves, colour maps, telecine, motion interpolation | overlay, blur, blend, morphology, tone mapping, scopes | V360, Fourier, stylise, quality measures, denoisers, rest of the scopes |
| Audio filters, resampler | resampler, volume, fade, mix, pan, loudnorm, dynaudnorm, biquads, channel filters, trim | delay, compand, aiir, chorus, phaser | dynamics, FFT filters, silence, tempo, visualisations |
| Engine, shared code | protocols, sync queue, expressions, parsing, rationals, layouts, option handling | ffmpeg, filters, ffprobe, frames | hashes, AES, DES, fluent filter classes, text output |
| Ported encoders | control, rate control, headers and bitstream of all; VP8 mostly | VP9 main file, mode choice | block coding, transforms, motion search, psychoacoustics |
| GPL filters, translator | all 34 filters, translator, most of its runtime | audio, zlib and format runtime | runtime of the demuxers |
