# Port status

Legend: [x] done and validated against the reference · [~] partial (see note) · [ ] not started

## Foundation
- [x] CI definitions disabled, solution layout, compiler-enforced no-unsafe rules
- [x] Reference build, compare/bench/FATE scripts, xUnit harness against the C binary
- [x] Rational, Frame/Packet pools, PixelFormats, ChannelLayout, CRC/Adler, BitReader/Writer, Vlc, Golomb
- [x] framecrc/framemd5/md5/crc/null/rawvideo muxers, yuv4mpeg demuxer, `ffmpeg-net` CLI

## Wave 1 (in progress, one agent each)
- [x] Lossless audio: FLAC, ALAC (decode+encode), WavPack, TTA (decode); byte-identical, 0.5-1.5x C
  - Missing: FLAC cholesky LPC, -err_detect, ID3v2 before FLAC; Monkey's Audio; FLAC chapters/cuesheet/pictures unchecked
  - Truncated packets from MOV (and other demuxers using IO.ReadPacket) lack the CORRUPT flag
  - `ffmpeg-net` exits 0 without output when every frame fails to decode; C writes headers and exits 69
- [x] PCM and ADPCM (decode+encode), WAV/W64/RF64/AIFF/AU/CAF, raw PCM, SwResample; byte-identical, 0.3-1.6x C
  - Missing: S/PDIF and SMV in WAV, gsm parser, AIFF cover art/ID3/replaygain, AMR in CAF, g722 trellis, game ADPCM variants, pcm_dvd/bluray
  - Ported but never exercised by a real input: pcm_f16le/f24le/lxf/sga/s24daud, adpcm aica
  - Re-check ac3-in-wav once the AC-3 demuxer is merged
  - An aresample output format the encoder rejects is refused; C inserts a second conversion
- [~] Transforms, AAC (LC/Main/LTP/LD/ELD/SBR/PS), MP1/2/3 decoders: within tolerance and faster than or equal to C
  - Missing: AAC encoder, ADTS muxer, LATM/LOAS, USAC, SSR, low-delay SBR, fixed-point mp1/mp2/aac, mp3 replaygain side data
  - al_sbr_ps_06_new looped as ADTS (corrupt PS at the joins): 78-81 dB, below the 90 dB rule; C with and without SIMD differs similarly
  - RDFT and DCT-II 512 are 2.4x C in microbenchmarks (unused so far; optimise before Opus/filters use them)
  - Damaged MP3/MP2 files: some damaged frames differ from C
- [ ] `ffmpeg-net`: -ss/-t/-to (currently rejected with an error)
- [ ] Merge Format/Mov/Mpeg4AudioConfig.cs with Codec/Aac/Mpeg4AudioConfig.cs
- [x] MPEG-1/2 video, IDCT, MPEG-PS/TS (decode ratio 0.96-1.29x of the C build)
  - Missing: MP4-to-Annex-B filter (H.264 from MP4 to TS fails with a clear error); LATM/DRA/multi-program TS muxing
  - HEVC/VVC-in-TS muxing is untested; AC-3/HEVC/Opus/AAC copies from PS/TS need a re-check once those parsers are merged
  - mpeg2_field_encoding.ts: last, truncated picture differs from C
  - TS-to-TS remux of ~400 MB is 2.6x C, mostly fixed startup/JIT (1.4x at 1.2 GB)
- [x] H.264 decoder, parser, raw demuxer: 185/185 JVT conformance streams identical; 1.2-1.6x C single threaded
  - Missing: slice/frame threading; SIMD for mixed MBAFF edges, 14-bit deblocking, chroma MC above 8 bits; 12/14-bit untested
  - Badly damaged streams: frame count matches, some damaged pictures differ (4/48 progressive 8-bit, 21/81 wider set)
  - 4 FATE reinit samples + extradata-reload-multi-stsd.mov need the tool to insert a scaler when parameters change mid-stream
- [x] image2, PNG/APNG, BMP, PNM, TGA, QOI, GIF (decode+encode), MJPEG (decode, fixed -q:v encode); 0.4-1.3x C
- [~] TIFF (decoder, no tiles/JPEG/DNG)
  - PNG encoder: same filtered data as C, compressed bytes differ (.NET zlib)
  - Missing: TIFF metadata, TIFF encoder, MJPEG rate control/trellis/slices, AVRn/SP5X/AMV
  - EXIF auto-rotation (C's CLI default) is not implemented; PNG stereo3d/cLLI/mDCV/eXIf side data missing
  - Differences: damaged JPEG scans, `-ignore_loop 0 -c copy` on APNG, input -r, pictures that change size mid-stream
  - Tool/Interleaver.cs is unused: remove
- [x] AVI (demux+mux, OpenDML); FFV1, HuffYUV/FFVHUFF, Ut Video (decode+encode); MagicYUV, Lagarith, ZMBV, ASV1/2, CineForm (decode); byte-identical, 0.8-1.7x C
  - FATE AVI stream copy: 118/129 framecrc, 115/129 remux identical. Most failures look like codecs that are not ported
    (canopus, cllc, imm6, cram, msrle, rscc): re-check when they are. qpeg/Clock.avi fails on a non-UTF-8 `strn`
  - Missing: ASV/ZMBV/MagicYUV/CineForm encoders, FFV1 two-pass
  - No samples for: FFV1 v4 PCM fallback, HuffYUV HYMT and classic v0/v1 tables
  - Differences: truncated MagicYUV slices; FFV1 grayf16 -coder 0 matches C only with -threads 1 (C is thread dependent)
- [ ] MOV/MP4, Matroska, generic demux layer
- [ ] SwScale and video filters

## Wave 2 (MPEG-4/ProRes, AAC encoder and HEVC in progress)
- [ ] AAC-LC encoder, ADTS muxer (packet sizes vary with rounding, so the size part of the encoder rule may need its own limit: ask the user with numbers)
- [x] Ogg (demux+mux), Vorbis, Opus, AC-3/E-AC-3 decoders: SNR >= 97 dB, 0.4-1.2x C
- [x] AC-3/E-AC-3 float encoders: same packet count, sizes and timestamps, SNR against the source within 0.02 dB of C, 0.7-1.2x C
  - Not byte-identical in general (MDCT rounding flips single mantissas; C also differs from itself with -cpuflags 0). Accepted by the
    user: see the rule for lossy audio encoders in CLAUDE.md
  - On near-pure 5.1 tones the port differs from C in 147/313 frames, C from itself in 41: suspected coupling coordinates, being investigated
  - Missing: Dirac/Theora headers in Ogg, S/PDIF AC-3 in WAV, ac3_fixed, eac3_core bsf
  - Re-check caf/opus*.caf (CAF is merged now), loewe.ts (AAC extradata), dovi-p7.ts (HEVC)
- [ ] `ffmpeg-net` accepts -frames:a and ignores it: implement or reject
- [x] VP7, VP8, VP9 (profiles 0-3), VP3/Theora, lossy and animated WebP decoders; 0.8-1.6x C
  - FATE vpx.mak: VP9 224/228, VP8 19/20, VP7 1/1, Theora 3/4 identical. Not verified: vp8-size-change, vp9-05-resize (need the scaler),
    trim-preroll and superframe-bsf (need -bsf), encparams (needs venc_data), frame-threads-qps
  - VP9 scaled references with synthetic random sizes: 13/33 differ at high quantizers (suspected out-of-range IDCT input, not traced)
  - Damaged VP8 streams: frame counts match, pixels identical in only 1/8
  - Missing: VP4, EXIF of still WebP, frame threading
  - When the scaler is merged: scale to the first frame's size by default, honour -noautoscale and output -s (now ignored silently)
- [ ] MPEG-4 Part 2/H.263, HEVC, ProRes
- [ ] FLV, IVF, subtitles
- [ ] Filter graph + SwScale/SwResample wired into `ffmpeg-net`, ffprobe equivalent

## Out of scope for now
Hardware acceleration, devices, network protocols, wrappers around external libraries (libx264 ...), remaining codecs.
