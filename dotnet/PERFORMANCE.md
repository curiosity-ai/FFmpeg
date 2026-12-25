# Measured speed

CPU time of the port divided by that of the C build with its assembly, one thread each, after warm-up (no JIT time). Target: at most 1.15.
Measured 2026-12-25 on a quiet machine: Intel Xeon, 4 CPUs at 2.7 GHz, .NET 11.0.1. The second ratio is the port limited to AVX2 against the
same C build. Reproduce with `tools/perf-report.sh`; ratios of tests that take only a few dozen milliseconds are rough.

| Test | C ms | C# ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|---|
| h264 decode | 292 | 288 | 0.99 | 1.00 |
| h264-10bit decode | 288 | 274 | 0.95 | 0.96 |
| hevc decode | 238 | 242 | 1.02 | 1.04 |
| hevc-10bit decode | 190 | 198 | 1.04 | 1.03 |
| vp8 decode | 123 | 111 | 0.90 | 0.92 |
| vp9 decode | 185 | 161 | 0.87 | 0.90 |
| theora decode | 98 | 101 | 1.03 | 1.06 |
| mpeg2 decode | 110 | 112 | 1.01 | 1.03 |
| mpeg4 decode | 114 | 122 | 1.07 | 1.09 |
| mjpeg decode | 150 | 117 | 0.78 | 0.81 |
| prores decode | 215 | 217 | 1.01 | 1.02 |
| dnxhd decode | 354 | 359 | 1.01 | 1.01 |
| ffv1 decode | 677 | 609 | 0.90 | 0.90 |
| huffyuv decode | 449 | 423 | 0.94 | 0.94 |
| utvideo decode | 227 | 151 | 0.66 | 0.67 |
| png decode | 382 | 313 | 0.82 | 0.78 |
| flac decode | 797 | 355 | 0.45 | 0.51 |
| alac decode | 1590 | 883 | 0.56 | 0.59 |
| wavpack decode | 734 | 415 | 0.57 | 0.59 |
| tta decode | 540 | 530 | 0.98 | 0.96 |
| aac decode | 627 | 138 | 0.22 | 0.25 |
| mp3 decode | 1413 | 435 | 0.31 | 0.37 |
| ac3 decode | 923 | 312 | 0.34 | 0.38 |
| vorbis decode | 1435 | 350 | 0.24 | 0.30 |
| opus decode | 2093 | 959 | 0.46 | 0.53 |
| vvc decode | 926 | 975 | 1.05 | 1.09 |
| vc1 decode | 297 | 303 | 1.02 | 1.05 |
| rv40 decode | 310 | 318 | 1.03 | 1.04 |
| vp6 decode | 194 | 118 | 0.61 | 0.70 |
| snow decode | 89 | 89 | 1.00 | 1.00 |
| ffv1 encode | 1155 | 923 | 0.80 | 0.80 |
| huffyuv encode | 220 | 134 | 0.61 | 0.62 |
| utvideo encode | 176 | 129 | 0.74 | 0.74 |
| mjpeg encode | 346 | 276 | 0.80 | 0.79 |
| prores encode | 561 | 403 | 0.72 | 0.72 |
| png encode | 1865 | 594 | 0.32 | 0.32 |
| flac encode | 130 | 78 | 0.60 | 0.67 |
| alac encode | 242 | 190 | 0.78 | 0.84 |
| aac encode | 849 | 493 | 0.58 | 0.58 |
| ac3 encode | 168 | 109 | 0.65 | 0.72 |
| eac3 encode | 163 | 109 | 0.67 | 0.76 |
| mpeg4 encode | 230 | 221 | 0.96 | 0.94 |
| mpeg2 encode | 260 | 272 | 1.05 | 1.00 |
| dnxhd encode | 1413 | 1512 | 1.07 | 1.04 |
| scale down | 54 | 44 | 0.81 | 0.86 |
| scale up 1080p | 137 | 134 | 0.98 | 1.01 |
| scale up 4K | 264 | 201 | 0.76 | 0.83 |
| scale 10 bit | 68 | 46 | 0.68 | 0.93 |
| yuv to rgb24 | 104 | 75 | 0.73 | 0.76 |
| rgb round trip | 166 | 134 | 0.81 | 0.80 |
| filter yadif | 139 | 137 | 0.98 | 1.03 |
| filter transpose | 65 | 62 | 0.95 | 0.91 |
| filter overlay | 105 | 76 | 0.72 | 0.73 |
| aresample | 81 | 59 | 0.73 | 0.73 |
| remux mp4 to mkv | 298 | 187 | 0.63 | 0.61 |
| dirac decode | 50 | 54 | 1.09 | 1.08 |
| roq decode | 26 | 19 | 0.74 | 0.76 |
| lscr decode | 179 | 152 | 0.85 | 0.79 |
| escape124 decode | 11 | 7 | 0.63 | 0.63 |
| als decode | 182 | 124 | 0.68 | 0.65 |
| dst decode | 10 | 8 | 0.77 | 0.77 |
| filter atadenoise | 123 | 99 | 0.80 | 0.80 |
| filter bm3d | 11972 | 2624 | 0.22 | 0.21 |
| filter colorcorrect | 41 | 28 | 0.69 | 0.71 |
| filter displace | 95 | 53 | 0.55 | 0.55 |
| filter deblock | 81 | 35 | 0.44 | 0.43 |
| filter deband | 201 | 193 | 0.96 | 0.91 |
| filter histogram | 57 | 39 | 0.68 | 0.69 |
| filter nlmeans | 2409 | 2364 | 0.98 | 0.97 |
| filter hqdn3d | 144 | 150 | 1.04 | 1.05 |
| filter gblur | 86 | 77 | 0.89 | 1.03 |
| filter unsharp | 148 | 55 | 0.37 | 0.37 |
| filter bwdif | 42 | 37 | 0.88 | 0.88 |
| filter eq | 39 | 23 | 0.60 | 0.66 |
| filter curves | 88 | 72 | 0.82 | 0.83 |
| filter rotate | 284 | 174 | 0.61 | 0.63 |
| filter minterpolate | 64 | 26 | 0.40 | 0.39 |
| bayer to rgb24 | 125 | 95 | 0.76 | 0.77 |
| float gbrap to yuv | 289 | 236 | 0.82 | 1.10 |
| 10 bit to float | 274 | 249 | 0.91 | 0.96 |
| filter adecorrelate | 144 | 126 | 0.87 | 0.86 |
| filter loudnorm | 1212 | 685 | 0.57 | 0.59 |
| filter equalizer | 70 | 49 | 0.70 | 0.67 |
| filter acompressor | 121 | 107 | 0.88 | 0.83 |
| filter atempo | 114 | 85 | 0.75 | 0.77 |
| filter afftdn | 401 | 234 | 0.58 | 0.54 |
| filter dynaudnorm | 77 | 68 | 0.89 | 0.93 |
| opus encode | 1733 | 946 | 0.55 | 0.55 |
| vorbis encode | 959 | 407 | 0.42 | 0.43 |
| aptx_hd encode | 499 | 371 | 0.74 | 0.74 |
| exr encode | 108 | 68 | 0.63 | 0.69 |
| tiff encode | 136 | 37 | 0.27 | 0.27 |

## Real clips of the main video codecs

The samples that take C longest, each opened as often as needed for about 0.4 s of C time. One table row above can hide a slow code path, these
are meant to find them. Short clips are opened up to 20 times in one run, which costs the port more than C (cache): DCI_A_3 and PHSH_B_1 are at 0.95 and
1.04 when opened once. Single measurements vary by about 0.05, clips limited by memory speed by more. Bold: above 1.15.

| Clip | C ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|
| h264: mov/buck480p30_na.mp4 | 3922 | 0.93 | 0.92 |
| h264: h264/h264refframeregression.mp4 | 1706 | 1.10 | **1.16** |
| h264: h264/twofields_packet.mp4 | 1056 | 1.09 | 1.08 |
| h264: h264/unescaped_extradata.mp4 | 633 | 0.87 | 0.85 |
| h264: h264/extreme-plane-pred.h264 | 849 | 0.88 | 0.88 |
| h264: h264/test-4867.flv | 783 | 0.69 | 0.70 |
| h264: h264/wwwq_cut.mp4 | 621 | **1.17** | 1.14 |
| h264: mkv/spherical.mkv | 727 | 0.51 | 0.62 |
| h264: mov/spherical.mov | 591 | 0.68 | 0.57 |
| h264: h264/bbc2.sample.h264 | 640 | **1.19** | **1.23** |
| h264: filter/242_4.mkv | 462 | 1.09 | 1.10 |
| h264: mov/mp4-init-nonkeyframe.mp4 | 594 | 1.10 | 1.13 |
| h264: nellymoser/nellymoser-discont.flv | 497 | 0.96 | 0.95 |
| h264: h264/crew_cif_timecode-2.h264 | 501 | 1.03 | 0.85 |
| h264: flv/multitrack.flv | 525 | 0.95 | 1.06 |
| h264: flv/Enigma_Principles_of_Lust-part.flv | 529 | 0.87 | 0.85 |
| hevc: hevc/dv84.mov | 1337 | 1.12 | **1.16** |
| hevc: hxvs/A231130_171422_171436.bin | 1329 | 1.02 | 0.90 |
| hevc: hevc/paramchange_yuv420p_yuv420p10.hevc | 918 | 0.99 | 1.12 |
| hevc: hevc/pico-mv-hevc.mp4 | 727 | 1.02 | 0.79 |
| hevc: hevc/two_first_slice.mp4 | 568 | 0.93 | 1.10 |
| hevc: hevc/food.hevc | 504 | 0.83 | 0.94 |
| hevc: hevc/alpha.mp4 | 520 | 0.96 | 1.01 |
| hevc: hevc/paired_fields.hevc | 503 | 0.96 | 0.94 |
| hevc: hevc/multiview.mov | 460 | 0.82 | 0.76 |
| hevc: mov/dovi-p7-hvce.mp4 | 481 | 0.65 | 0.81 |
| hevc: mkv/dovi-p7-hvce.mkv | 474 | 0.82 | 0.86 |
| hevc: hevc/pir.hevc | 422 | 0.99 | 0.94 |
| hevc: mov/dovi-p7.mp4 | 523 | 0.85 | 0.87 |
| hevc: mov/dovi-p5.mp4 | 492 | 0.91 | 0.92 |
| hevc: mov/dovi-p81.mp4 | 507 | 0.88 | 0.88 |
| hevc: mpegts/dovi-p7.ts | 507 | 0.92 | 0.89 |
| vp9: vp9-test-vectors/vp90-2-15-segkey_adpq.webm | 425 | 1.10 | 1.14 |
| vp9: vp9-test-vectors/vp90-2-trac4359.webm | 639 | 0.93 | 0.93 |
| vp9: vp9-test-vectors/vp90-2-09-lf_deltas.webm | 426 | 0.94 | 0.94 |
| vp9: vp9-test-vectors/vp90-2-10-show-existing-frame.webm | 381 | 0.80 | 0.80 |
| vp9: vp9-test-vectors/vp90-2-16-intra-only.webm | 487 | 0.82 | 0.83 |
| vp9: vp9-test-vectors/vp90-2-tiling-pedestrian.webm | 407 | 1.05 | 1.05 |
| vp9: vp9-test-vectors/vp93-2-20-12bit-yuv440.webm | 298 | 0.86 | 0.84 |
| vp9: vp9-test-vectors/vp90-2-00-quantizer-00.webm | 369 | 0.89 | 0.88 |
| vp9: vp9-test-vectors/vp90-2-2pass-akiyo.webm | 231 | 0.76 | 0.76 |
| vp9: vp9-test-vectors/vp90-2-00-quantizer-01.webm | 286 | 0.81 | 0.81 |
| vp9: vp9-test-vectors/vp93-2-20-10bit-yuv440.webm | 211 | 0.80 | 0.80 |
| vp9: vp9-test-vectors/vp90-2-00-quantizer-02.webm | 245 | 0.83 | 0.82 |
| vvc: vvc-conformance/10b422_L_5.bit | 604 | **1.18** | **1.23** |
| vvc: vvc-conformance/ACT_A_3.bit | 813 | 1.06 | 1.09 |
| vvc: vvc-conformance/APSALF_A_2.bit | 572 | 1.00 | 1.03 |
| vvc: vvc-conformance/APSLMCS_D_1.bit | 452 | 0.98 | 1.04 |
| vvc: vvc-conformance/APSMULT_A_4.bit | 457 | 1.12 | **1.18** |
| vvc: vvc-conformance/AUD_A_3.bit | 584 | 1.10 | 1.11 |
| vvc: vvc-conformance/BOUNDARY_A_3.bit | 891 | 1.06 | 1.13 |
| vvc: vvc-conformance/BUMP_A_2.bit | 697 | 1.10 | **1.21** |
| vvc: vvc-conformance/CROP_B_4.bit | 1905 | 0.96 | 1.01 |
| vvc: vvc-conformance/CodingToolsSets_A_2.bit | 278 | 0.83 | 0.91 |
| vvc: vvc-conformance/DCI_A_3.bit | 352 | **1.30** | **1.28** |
| vvc: vvc-conformance/FIELD_A_4.bit | 479 | **1.20** | **1.21** |
| vvc: vvc-conformance/GDR_B_2.bit | 490 | **1.23** | **1.22** |
| vvc: vvc-conformance/HRD_A_3.bit | 502 | **1.17** | 1.14 |
| vvc: vvc-conformance/IBC_B_Tencent_2.bit | 348 | 1.06 | 1.09 |
| vvc: vvc-conformance/PHSH_B_1.bit | 412 | **1.24** | **1.31** |
| vvc: vvc-conformance/POC_A_1.bit | 469 | 1.03 | 1.07 |
| vvc: vvc-conformance/PPS_B_1.bit | 574 | **1.16** | **1.18** |
| vvc: vvc-conformance/RAP_A_1.bit | 304 | 0.86 | 0.92 |
| vvc: vvc-conformance/RPR_A_4.bit | 495 | 1.04 | 1.05 |
| vvc: vvc-conformance/SAO_A_3.bit | 962 | 1.08 | 1.09 |
| vvc: vvc-conformance/SCALING_A_1.bit | 564 | **1.16** | 1.15 |
| vvc: vvc-conformance/SLICES_A_3.bit | 615 | 0.90 | 0.93 |
| vvc: vvc-conformance/SPS_B_1.bit | 608 | **1.19** | **1.18** |
| vvc: vvc-conformance/STILL_B_1.bit | 448 | 1.04 | 1.06 |
| vvc: vvc-conformance/SUBPIC_A_3.bit | 486 | 0.81 | 0.84 |
| vvc: vvc-conformance/SUBPIC_C_ERICSSON_1.bit | 517 | 1.08 | 1.08 |
| vvc: vvc-conformance/TILE_A_2.bit | 565 | 1.01 | 1.03 |
| vvc: vvc-conformance/WPP_A_3.bit | 704 | **1.17** | 1.14 |
| vvc: vvc-conformance/WP_A_3.bit | 573 | 1.05 | 1.07 |
| vvc: vvc-conformance/WRAP_A_4.bit | 648 | 1.07 | 1.10 |

## Every decoder

`tools/decoder-speed.sh`, two measurements at a time, with AVX-512: 308 decoders with a sample, 287 of them at least as fast as C, 2 above 1.15.
Highest ratios: hevc 1.24, vp8 1.21, tiertexseqvideo 1.10, cavs 1.09, vp9 1.08, hq_hqa 1.08, tiff 1.08, vc1 1.07. The HEVC clip (dv84.mov) and the VP8 clip (frame_size_change.webm) are at 1.12 and 1.05 since the last fixes.

## Every encoder

`tools/encoder-speed.sh`, two measurements at a time, with AVX-512: 166 encoders, 152 of them at least as fast as C, 0 above 1.15.
Highest ratios: jpeg2000 1.10, dnxhd 1.10, pcx 1.10, dvvideo 1.09, msmpeg4 1.09, vc2 1.08, mpeg4 1.08, msmpeg4v2 1.08.

## Filters

`tools/filter-speed.sh`, default options, two measurements at a time, with AVX-512: 302 filters with one input and one output, 286 of them
at least as fast as C, 1 above 1.15. Highest ratios: super2xsai 1.19, blurdetect 1.09, readeia608 1.09, entropy 1.09, hqdn3d 1.08, perspective 1.07, pixelize 1.07, shufflepixels 1.05.
`pullup` measured 1.18-1.22 earlier the same day and 1.00 in the last run. Options can be slower than the defaults: colorchannelmixer with `pc` 1.28-1.37,
bilinear lenscorrection 1.18-1.24.
Filters that need options, several inputs or a special source are only covered by the first table and by single measurements during development.

## Threads

Wall time, port / C, with the same number of threads (`tools/bench-threads.sh`), 2026-12-25 on the 4 CPU machine.

| Decoder | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| H.264 | 1.00 | 0.87 | 0.65 |
| HEVC | 1.03 | 0.98 | 1.01 |
| VP9 | 0.90 | 0.96 | 1.03 |
| VVC | 1.02 | 0.91 | 1.14 |
| MPEG-2 | 1.07 | 0.97 | 1.10 |
| MPEG-4 | 1.13 | 1.31 | 1.81 |
| FFV1 | 0.91 | 0.95 | 1.00 |
| ProRes | 1.03 | 0.97 | 0.97 |

A longer MPEG-4 clip gives 1.40 with 4 threads: the port reads the bitstream of all pictures on one thread and only spreads the reconstruction,
C spreads both. The 1.15 target is for one thread.
