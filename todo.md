# Port status

Legend: [x] done and validated against the reference · [~] partial (see note) · [ ] not started

## Definition of finished
`dotnet/tools/coverage.sh -m` lists the components of the C build that the port lacks. At the start of wave 3: decoders 114 of 516,
encoders 63 of 177, demuxers 106 of 374, muxers 81 of 193, filters 51 of 477 (a few are only named differently).
Finished = every component of this C build except the "out of scope" list at the end, each compared with C, and every speed target
measured with a ratio of at most 2.0.

## Sample sweep
`dotnet/tools/fate-sweep.sh` compares demux, decode and remux of 1666 FATE samples with C. Last run (main with port/oldvideo round 2): 1624 identical, 37 with
known gaps only (28 of them need an AV1 decoder, which C lacks in this build too), 5 different:
- wmav2 loses about half of the frames: mss1/screen_codec.wmv, wav/FLCL_Ending_My-short.wav. Fixed on port/audiodec
- speex in AVI (vp5/potter512-400-partial.avi): decoder does not open. Fixed on port/audiodec
- SACD demuxer missing (1 sample)
- wmavoice/streaming_CBR-19K.wma: 70.8 dB; C with against without SIMD gives 71.5 dB

## Speed targets
`dotnet/tools/perf-report.sh` measures them all. Interim numbers from a busy machine: VVC 1.28x (1.24x without AVX-512), HEVC about 1.2x,
VC-1 1.76x (1.83x). The whole table has to be repeated on a quiet machine, and once without AVX-512.

## Foundation
- [x] CI definitions disabled, solution layout, compiler-enforced no-unsafe rules
- [x] Reference build, compare/bench/FATE scripts, xUnit harness against the C binary
- [x] Rational, Frame/Packet pools, PixelFormats, ChannelLayout, CRC/Adler, BitReader/Writer, Vlc, Golomb
- [x] framecrc/framemd5/md5/crc/null/rawvideo muxers, yuv4mpeg demuxer, `ffmpeg-net` CLI

## Wave 1
- [x] Lossless audio: FLAC, ALAC (decode+encode), WavPack, TTA (decode); byte-identical, 0.5-1.5x C
  - Missing: FLAC cholesky LPC, -err_detect, ID3v2 before FLAC; FLAC chapters/cuesheet/pictures unchecked
  - Truncated packets from MOV (and other demuxers using IO.ReadPacket) lack the CORRUPT flag
- [x] PCM and ADPCM (decode+encode), WAV/W64/RF64/AIFF/AU/CAF, raw PCM, SwResample; byte-identical, 0.3-1.6x C
  - Missing: S/PDIF and SMV in WAV, gsm parser, AIFF cover art/ID3/replaygain, AMR in CAF, g722 trellis, game ADPCM variants, pcm_dvd/bluray
  - Ported but never exercised by a real input: pcm_f16le/f24le/lxf/sga/s24daud, adpcm aica
  - Re-check ac3-in-wav once the AC-3 demuxer is merged
  - An aresample output format the encoder rejects is refused; C inserts a second conversion
- [~] Transforms, AAC (LC/Main/LTP/LD/ELD/SBR/PS), MP1/2/3 decoders: within tolerance and faster than or equal to C
  - Missing: USAC MPS212 (C outputs the downmix), SSR, low-delay SBR, fixed-point mp1/mp2/aac, mp3 replaygain side data
  - al_sbr_ps_06_new looped as ADTS (corrupt PS at the joins): 78-81 dB, below the 90 dB rule; C with and without SIMD differs similarly
  - RDFT and DCT-II 512 are 2.4x C in microbenchmarks (unused so far; optimise before Opus/filters use them)
  - Damaged MP3/MP2 files: some damaged frames differ from C
- [ ] Merge Format/Mov/Mpeg4AudioConfig.cs with Codec/Aac/Mpeg4AudioConfig.cs
- [x] MPEG-1/2 video, IDCT, MPEG-PS/TS (decode ratio 0.96-1.29x of the C build)
  - Missing: MP4-to-Annex-B filter (H.264/HEVC from MP4 to TS fails with a clear error); LATM (LatmMuxer exists now)/DRA/multi-program TS muxing
  - HEVC/VVC-in-TS muxing is untested; AC-3/HEVC/Opus/AAC copies from PS/TS need a re-check once those parsers are merged
  - mpeg2_field_encoding.ts: last, truncated picture differs from C
- [x] H.264 decoder, parser, raw demuxer: 185/185 JVT conformance streams identical; 1.2-1.6x C single threaded
  - Missing: slice/frame threading; SIMD for mixed MBAFF edges, 14-bit deblocking, chroma MC above 8 bits; 12/14-bit untested
  - Badly damaged streams: frame count matches, some damaged pictures differ (4/48 progressive 8-bit, 21/81 wider set)
- [x] image2, PNG/APNG, BMP, PNM, TGA, QOI, GIF (decode+encode), MJPEG (decode, fixed -q:v encode); 0.4-1.3x C
- [~] TIFF (decoder, no tiles/JPEG/DNG)
  - PNG encoder: same filtered data as C, compressed bytes differ (.NET zlib)
  - Missing: TIFF metadata, TIFF encoder, MJPEG rate control/trellis/slices, AVRn/SP5X/AMV
  - Differences: damaged JPEG scans, `-ignore_loop 0 -c copy` on APNG, input -r, pictures that change size mid-stream
- [x] AVI (demux+mux, OpenDML); FFV1, HuffYUV/FFVHUFF, Ut Video (decode+encode); MagicYUV, Lagarith, ZMBV, ASV1/2, CineForm (decode); byte-identical, 0.8-1.7x C
  - FATE AVI stream copy: 118/129 framecrc, 115/129 remux identical. Most failures look like codecs that are not ported
    (canopus, cllc, imm6, cram, msrle, rscc): re-check when they are. qpeg/Clock.avi fails on a non-UTF-8 `strn`
  - Missing: ASV/ZMBV/MagicYUV/CineForm encoders, FFV1 two-pass
  - No samples for: FFV1 v4 PCM fallback, HuffYUV HYMT and classic v0/v1 tables
  - Differences: truncated MagicYUV slices; FFV1 grayf16 -coder 0 matches C only with -threads 1 (C is thread dependent)
- [x] MOV/MP4 (incl. fragmented), Matroska/WebM, generic demux layer: 28/28 own remuxes identical; 0.8-1.3x C against a plain C read/write loop
  - Many FATE remux differences were caused by codecs that have been merged since: re-run
  - To check: rot.mp4, rot90.mp4, v_prores_ks.mov, prores_bz2/zlib.mkv, end_discard.mkv, h264 cropdetect1/invalid_elst SAR, mov-t35-*
  - Missing: encryption, HEIF/AVIF, IAMF, uncv, DV audio in MOV, external dref, RTP hinting, bz2 compression
  - Matroska BitDepth of MP2 differs: C's default decoder is the fixed-point one, which is not ported
  - Demuxers allocate 110-380 B per packet
- [x] SwScale: 114,652 format conversions identical, 8 differ (gbrpNle to/from gbrapNle, where C copies half of each row); upscaling to 4K 0.84x C,
  with and without AVX-512
- [x] Audio decoders: DTS, TrueHD/MLP, WMA (all), ATRAC, AMR, G.72x, Cook, SIPR, RealAudio, Musepack, Dolby E, fixed-point AAC/AC-3/MP3 and more, with
  parsers and raw containers; encoders dca, mlp, truehd, wmav1/2, ac3_fixed, g723_1, real_144, nellymoser, aptx, sbc, s302m, dfpwm
  - Over the speed limit: ALS als_07 whole command 2.46x (decoder 1.64x). Close: dst 1.93, s302m encoder 1.90 (short references). In work
  - Test tolerances to replace: Nellymoser encoder allows 3 differing packets of about 520 (C with against without SIMD: 1); EVRC random bits
    use selected seeds, because C reads before its buffer for others
  - ffwavesynth compiles but is untested; DTS downmix side data and CRC checks missing
- [x] Audio filters, audio sources, audio visualisers and the shared f_* filters: all of the C build. Byte-identical, except
  - identical to C -cpuflags 0 only (port vs default C, SNR): superequalizer 130-135 dB, afftdn 141-144, afir 136-174, aiir/firequalizer >= 118,
    surround 67 (as C against itself), sinc phase=0/100 39/25 (C differs from itself too); showwaves/showspectrum/showcqt +-1 per pixel
  - arnndn 128-147 dB; showspectrum of 5.1 float with mode=separate and an FFT that is no power of 2: +-1, also against scalar C. Open
  - graphmonitor counts queues differently in graphs with splits; hue ignores run-time commands
  - C defects: streamselect with 2 outputs aborts, anequalizer curves=1 fails, showcwt hangs with a padded FFT of 262144
  - Speed: at most 2.0x; slowest afir minp=1024 1.95, agraphmonitor 1.92, adecorrelate 1.83
- [x] Video filters: 470 of 477 filters in total; missing are hwupload/hwdownload/hwmap (hardware) and the buffer endpoints. Byte-identical, except
  - differs from C with SIMD about as much as C differs from itself without: uspp, fftfilt, convolve, fftdnoiz, bm3d (group=8:sigma=300: max 35, C 159),
    sobel with delta < 0, v360 16-bit bilinear near 65535. Automatic scaling without accurate_rnd: as noted for SwScale
  - C varies between runs: greyedge, pp7, elbg without seed, xstack fill=none, maskfun fill; corr and pseudocolor (4:2:0) depend on C's thread count
  - Missing: overlay with premultiplied alpha, drawbox box_source, uspp with codecs other than snow. **SwScale has no float formats** (gbrpf32,
    grayf32, rgbf32, yaf32 ...), so filters that need them (exposure, ...) fail when a conversion has to be inserted
  - Not compared: fieldhint, fieldmatch/find_rect logs with matches, lut1d .cube/.csp, ccrepack with real captions, qp tables and motion vectors of
    real decoders, ciescope xyz12le, framepack/addroi side data, cellauto from file. graphmonitor names the graph's ends differently
  - Speed: at most 2.0x; closest gainmap (luma) 1.99, atadenoise 1.93, displace mirror 1.90, bayer 1.89, bm3d 1.88, colorcorrect 1.86
  - atempo=0.8 on a 5.1 float file differs (SNR 31 dB, same length) although all C code paths agree: a near-tie in its correlation search, where
    scaling the input by 1 +- 1e-7 makes C jump as well. Other settings are identical. Unresolved
  - lut3d lacks float RGB; volume replaygain is not supported; yadif yuv420p14 and nv12 boxblur mismatches to be re-checked

## Wave 2
- [x] AAC-LC encoder (nmr, twoloop, fast), ADTS and LATM/LOAS, USAC frequency-domain decoding; encoder 0.6-1.1x C
  - Encoder packets are byte-identical to the C build with -cpuflags 0, which is the rule for this encoder (user decision, CLAUDE.md).
    Against C with SIMD, for the port and scalar C alike (10 encodes): sizes differ in 0-96 % of the packets, bitrate -0.33..+0.50 %,
    SNR -0.31..+0.21 dB; packet counts and timestamps are equal
  - USAC SBR/complex prediction only validated with synthetic streams; 768-sample frames not at all
  - Missing: ID3 chapters/cover art in ADTS, SKIP_SAMPLES discard on encoder input
- [x] Ogg (demux+mux), Vorbis, Opus, AC-3/E-AC-3 decoders: SNR >= 97 dB, 0.4-1.2x C
- [x] AC-3/E-AC-3 float encoders: same packet count, sizes and timestamps, SNR against the source within 0.02 dB of C, 0.7-1.2x C
  - Not byte-identical in general (MDCT rounding flips single mantissas; C also differs from itself with -cpuflags 0). Accepted by the
    user: see the rule for lossy audio encoders in CLAUDE.md
  - Differences on near-pure 5.1 tones (147/313 frames) are MDCT rounding only: fed with C's coefficients the packets are identical
  - Missing: Dirac/Theora headers in Ogg, S/PDIF AC-3 in WAV, ac3_fixed, eac3_core bsf
  - Re-check loewe.ts (AAC-LATM), dovi-p7.ts (HEVC)
- [x] VP7, VP8, VP9 (profiles 0-3), VP3/Theora, lossy and animated WebP decoders; 0.8-1.6x C
  - FATE vpx.mak: VP9 224/228, VP8 19/20, VP7 1/1, Theora 3/4 identical. Not verified:
    trim-preroll and superframe-bsf (need -bsf), encparams (needs venc_data), frame-threads-qps
  - VP9 scaled references with synthetic random sizes: 13/33 differ at high quantizers (suspected out-of-range IDCT input, not traced)
  - Damaged VP8 streams: frame counts match, pixels identical in only 1/8
  - Missing: VP4, EXIF of still WebP, frame threading
- [x] HEVC decoder, parser, raw demuxer: 166/166 conformance streams identical; 1.0-1.2x C single threaded
  - Allocates 100-220 KB per frame: breaks the no-garbage rule, fix
  - Missing: threading, alpha layer (hevc/alpha.mp4), MV-HEVC, SCC, extended_precision; 12-bit SIMD
  - Differences: damaged two_first_slice.mp4, last frame of loewe.ts
- [x] MPEG-4 Part 2, H.263, FLV1, MSMPEG4 v1-3, WMV1/2, ProRes (prores, prores_ks), DNxHD, DV (decode+encode); FLV, IVF; 0.6-1.5x C
  - Missing: MPEG-4 studio profile, ProRes parser, FLV Annex B HEVC and ADTS PCE
  - MPEG-4/H.263 decoding allocates 25-32 KB per frame
- [ ] PsContext all-pass filter is recursive but uses MultiplyAddEstimate (no mismatch seen)
- [x] `ffmpeg-net`: seeking and trimming, several inputs/outputs, -filter_complex, bitstream filters, autorotation, C's exit codes and defaults;
  options without an implementation are rejected
- [x] `ffmpeg-net probe` (ffprobe, all 7 writers). Differences left are missing decoders/parsers, HEVC alpha/LCEVC/Dolby Vision side data
  - The tool lacks: -copytb (rejected), view specifiers, LCEVC parser, ffmetadata muxer
  - Damaged input: h264-slices.h264 and mpeg4-h263p.h263 differ for some seeds; -err_detect ignore_err for h263, msmpeg4v2, flv1
  - Scaling without accurate_rnd (C's default) is byte-identical to C -cpuflags 0; against C with SIMD the maximum difference is 1, as for C
    itself (420 to rgb24: identical to C with SIMD, C itself differs by 3)
  - Float decoders to s16: maximum difference 1, on up to 0.065% of samples; C against itself 1, up to 0.063%
- [x] Encoders: MPEG-1/2/4, H.261/263, FLV, MSMPEG4 v2/v3, WMV1/2, RV10/20, SpeedHQ, MJPEG/AMV/LJPEG, DNxHD/HR, DV, Snow, SVQ1; Snow decoder;
  MPEG program stream muxers. Byte-identical packets with equal thread counts
  - C encodes these with slice threads by default, which changes the bitstream; the port always uses one: pass -threads 1 to C to compare
  - h263p at custom sizes with aspect ratio terms above 255: C writes a corrupt header, the port a valid one (deliberate difference)
  - ljpeg 4:2:2 at sizes that are no multiple of the block: C codes memory outside the picture
  - Missing: DV muxer, -target, UltraHDR gain maps, faan IDCT, dnxhd trellis
- [~] VC-1/WMV3, MSS1/2, RV10-60, VP4/5/6, SVQ1/3, H.261, IPU, CAVS, VVC, APV decoders; EVC, AV1 (Annex B, OBU) containers and parsers:
  all 90 samples are identical that C can decode
  - VVC speed fixed: deblocking and transforms vectorised. H.274 film grain (H.264, HEVC, VVC), HEVC alpha, MV-HEVC and -view_ids done
  - VC-1 1.71-1.78x, RV40 1.51x. Interlaced VC-1 with two motion vectors allocates 68 KB per frame
  - Error concealment done; damaged files differ only where C varies itself. vc1image/wmv3image untested (no samples); AOM film grain from T.35 missing
  - AV1 decoding is out of scope: C has no software decoder in this build either
  - av1: C itself only decodes with hardware
- [x] Containers: ASF, WTV, RealMedia, MXF, GXF, NUT, NSV, HLS, DASH, Smooth Streaming, HDS, segment, tee, fifo, concat, spdif, SWF, AVIF/HEIF, CENC and
  about 100 small ones, mostly translated from the C source by `tools/c2cs`
  - Ported but never compared (no sample): ivr, mvr, msnwctcp, a64, uncodedframecrc, nist, pvf, sds, sdx, dhav, ifv, ser, vpk; HLS live reload
  - Bitstream filters: 58 of 58. IAMF, -stream_group, HEIF/AVIF grids, LCEVC merging, cbcs/AV1/VP9 encryption, HLS SAMPLE-AES, HDR10+/Dolby Vision side
    data, MPEG-4 studio profile done
  - Over the limit on a tiny input: raw VVC with -c copy 3.23x (13 ms against 4). Bitstream filters allocate per packet. In work
  - extract_extradata passes length-prefixed packets through, C rejects them; missing: AVI GAB2 subtitles and DV type 1, Annex B VVC in FLV
  - Smooth Streaming with -b:a 0 equals C -cpuflags 0
- [x] Older desktop, professional and game formats: 235 decoders, 29 encoders and their containers, mostly machine-translated (`tools/c2cs`)
  - All image formats and small video encoders too. Checked with generated streams (SyntheticTests) where no sample exists
  - Ported but never compared: video agm cdtoons clearvideo cpia cri gdv hnm4 imm5 mobiclip msa1 mvdv prosumer scpr sga xl prores_raw photocd rw2
    simbiosis_imx pgx xpm; adpcm agm circus ima_{acorn,escape,hvqm2,hvqm4,magix,moflex,pda} n64 psxc zork; cbd2 and gremlin dpcm; fastaudio,
    interplay_acm, misc4; about 35 demuxers. In work
  - Other compressed bytes than C (.NET's deflate), identical pictures: png, apng, zlib, flashsv, flashsv2, pdv, zmbv, exr zip, tiff deflate
  - C differs from itself: VC-2 above 8 bit with slices not a multiple of 4 wide (SSE4 against scalar, port = scalar); vmix (port = SIMD);
    RISE.BIK, networkBackbone, 4xm/version2, meetsquid vary between runs
  - Close to the speed limit: dirac main profile 1.99-2.01, roq 1.95, lscr 1.86-1.93, escape124 1.89. In work
  - Garbage per frame: jpeg2000/r3d 1-2 MB, imm6 52 KB, escape124 16 KB, 4xm 7.5 KB, indeo3 4.9 KB. In work
- [x] Threads (-threads N, -thread_type frame|slice; default 1): H.264, HEVC, VP8, VP9 (frame), HEVC WPP/tiles, H.264 slices, FFV1, ProRes, DNxHD, DV,
  HuffYUV, UtVideo, MagicYUV, Lagarith, PNG, TIFF. Same output as C on undamaged streams with 1 and 4 threads
  - Damaged streams can differ between 1 and N threads, as in C
  - Also VVC (entry points, WPP, CTU rows), MPEG-1/2 slices, VP9 slices, MPEG-4 frames, MJPEG, APV, WebP and other intra-only decoders
  - Not threaded though C is: RV30/40/60, VP3/Theora, VP6, CFHD, Mimic
  - Scaling still has to be measured on a quiet machine (tools/bench-threads.sh): at load 30-70, 4 threads took 2442 ms against 928 in C (MPEG-4) and
    3367 against 1629 (VVC) of wall time. H.264 with 4 threads allocated 91 KB per frame in a 60-frame clip; check with a longer one
  - Damaged CVPA1 (H.264): as C -cpuflags 0; C's SSE2 deblocking differs from its own scalar code
- [x] Subtitles: ASS, SRT, WebVTT, mov_text, SCC/closed captions, TTML and 11 older text formats; DVD, DVB, PGS and XSUB bitmaps; byte-identical
  - Missing: MCC, tedcaptions, teletext, ARIB; -max_error_rate in the tool (C exits 69); captions from video via lavfi
  - Deliberate size limits on damaged DVD/DVB subtitles that C does not have
- [x] Monkey's Audio (3.80-3.99): 19/19 FATE samples identical, 1.0-1.3x C
  - Untested: 8-bit. Allocates 4 KB per frame or more, not traced

## Later: refactoring
- [ ] Rewrite the machine-translated code (`src/FFmpeg.Codec/CPort/Gen`, `src/FFmpeg.Format/CPort/Gen`, about 110,000 lines for codecs) as idiomatic C#,
  most used components first; the comparisons with C stay as the safety net

## Out of scope for now
Hardware acceleration, devices, network protocols, wrappers around external libraries (libx264 ...).
