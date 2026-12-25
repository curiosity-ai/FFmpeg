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
are meant to find them. Single measurements vary by about 0.05, clips limited by memory speed by more. Bold: above 1.15.

| Clip | C ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|
| h264: mov/buck480p30_na.mp4 | 3840 | 0.95 | 0.96 |
| h264: h264/h264refframeregression.mp4 | 1728 | 0.98 | **1.32** |
| h264: h264/twofields_packet.mp4 | 1015 | 1.09 | 1.10 |
| h264: h264/unescaped_extradata.mp4 | 622 | 0.89 | 0.89 |
| h264: h264/extreme-plane-pred.h264 | 848 | 0.88 | 0.88 |
| h264: h264/test-4867.flv | 780 | 0.70 | 0.72 |
| h264: h264/wwwq_cut.mp4 | 619 | 1.15 | **1.16** |
| h264: mkv/spherical.mkv | 473 | **1.48** | **1.50** |
| h264: mov/spherical.mov | 463 | **1.45** | **1.48** |
| h264: h264/bbc2.sample.h264 | 600 | **1.20** | **1.18** |
| h264: filter/242_4.mkv | 449 | 1.10 | 1.09 |
| h264: mov/mp4-init-nonkeyframe.mp4 | 563 | 1.10 | 1.10 |
| h264: nellymoser/nellymoser-discont.flv | 496 | 0.97 | 0.99 |
| h264: h264/crew_cif_timecode-2.h264 | 489 | 1.05 | 1.05 |
| h264: flv/multitrack.flv | 455 | 1.07 | 1.07 |
| h264: flv/Enigma_Principles_of_Lust-part.flv | 483 | 0.95 | 0.99 |
| hevc: hevc/dv84.mov | 1157 | **1.17** | **1.55** |
| hevc: hxvs/A231130_171422_171436.bin | 1221 | 0.79 | 1.03 |
| hevc: hevc/paramchange_yuv420p_yuv420p10.hevc | 791 | **1.32** | **1.40** |
| hevc: hevc/pico-mv-hevc.mp4 | 641 | 1.01 | 1.03 |
| hevc: hevc/two_first_slice.mp4 | 436 | **1.17** | **1.17** |
| hevc: hevc/food.hevc | 449 | **1.88** | **1.89** |
| hevc: hevc/alpha.mp4 | 478 | 1.02 | 1.03 |
| hevc: hevc/paired_fields.hevc | 470 | **1.49** | **1.51** |
| hevc: hevc/multiview.mov | 418 | 0.90 | 0.88 |
| hevc: mov/dovi-p7-hvce.mp4 | 390 | 0.81 | 0.82 |
| hevc: mkv/dovi-p7-hvce.mkv | 451 | 0.86 | 0.85 |
| hevc: hevc/pir.hevc | 408 | 1.15 | **1.17** |
| hevc: mov/dovi-p7.mp4 | 481 | 0.90 | 0.91 |
| hevc: mov/dovi-p5.mp4 | 475 | 1.01 | 0.98 |
| hevc: mov/dovi-p81.mp4 | 499 | 0.97 | 0.96 |
| hevc: mpegts/dovi-p7.ts | 498 | 0.96 | 0.98 |
| vp9: vp9-test-vectors/vp90-2-15-segkey_adpq.webm | 423 | 1.11 | 1.11 |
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
| vvc: vvc-conformance/10b422_L_5.bit | 542 | **1.16** | **1.20** |
| vvc: vvc-conformance/ACT_A_3.bit | 813 | 1.06 | 1.09 |
| vvc: vvc-conformance/APSALF_A_2.bit | 572 | 1.00 | 1.03 |
| vvc: vvc-conformance/APSLMCS_D_1.bit | 452 | 0.98 | 1.04 |
| vvc: vvc-conformance/APSMULT_A_4.bit | 445 | 1.12 | 1.15 |
| vvc: vvc-conformance/AUD_A_3.bit | 576 | 1.09 | 1.11 |
| vvc: vvc-conformance/BOUNDARY_A_3.bit | 879 | 1.05 | 1.13 |
| vvc: vvc-conformance/BUMP_A_2.bit | 645 | 1.06 | 1.14 |
| vvc: vvc-conformance/CROP_B_4.bit | 1905 | 0.96 | 1.01 |
| vvc: vvc-conformance/CodingToolsSets_A_2.bit | 278 | 0.83 | 0.91 |
| vvc: vvc-conformance/DCI_A_3.bit | 336 | **1.27** | 1.14 |
| vvc: vvc-conformance/FIELD_A_4.bit | 455 | **1.22** | **1.20** |
| vvc: vvc-conformance/GDR_B_2.bit | 492 | **1.17** | **1.20** |
| vvc: vvc-conformance/HRD_A_3.bit | 506 | 1.12 | **1.16** |
| vvc: vvc-conformance/IBC_B_Tencent_2.bit | 348 | 1.06 | 1.09 |
| vvc: vvc-conformance/PHSH_B_1.bit | 393 | **1.26** | **1.29** |
| vvc: vvc-conformance/POC_A_1.bit | 469 | 1.03 | 1.07 |
| vvc: vvc-conformance/PPS_B_1.bit | 572 | 1.12 | 1.15 |
| vvc: vvc-conformance/RAP_A_1.bit | 304 | 0.86 | 0.92 |
| vvc: vvc-conformance/RPR_A_4.bit | 495 | 1.04 | 1.05 |
| vvc: vvc-conformance/SAO_A_3.bit | 962 | 1.08 | 1.09 |
| vvc: vvc-conformance/SCALING_A_1.bit | 566 | 1.12 | 1.13 |
| vvc: vvc-conformance/SLICES_A_3.bit | 615 | 0.90 | 0.93 |
| vvc: vvc-conformance/SPS_B_1.bit | 608 | **1.16** | 1.15 |
| vvc: vvc-conformance/STILL_B_1.bit | 448 | 1.04 | 1.06 |
| vvc: vvc-conformance/SUBPIC_A_3.bit | 486 | 0.81 | 0.84 |
| vvc: vvc-conformance/SUBPIC_C_ERICSSON_1.bit | 517 | 1.08 | 1.08 |
| vvc: vvc-conformance/TILE_A_2.bit | 565 | 1.01 | 1.03 |
| vvc: vvc-conformance/WPP_A_3.bit | 650 | **1.20** | **1.20** |
| vvc: vvc-conformance/WP_A_3.bit | 573 | 1.05 | 1.07 |
| vvc: vvc-conformance/WRAP_A_4.bit | 648 | 1.07 | 1.10 |

## Every decoder

`tools/decoder-speed.sh`, two measurements at a time, with AVX-512: 308 decoders with a sample, 287 of them at least as fast as C, 2 above 1.15.
Highest ratios: hevc 1.24, vp8 1.21, tiertexseqvideo 1.10, cavs 1.09, vp9 1.08, hq_hqa 1.08, tiff 1.08, vc1 1.07.

## Every encoder

`tools/encoder-speed.sh`, two measurements at a time, with AVX-512: 166 encoders, 152 of them at least as fast as C, 0 above 1.15.
Highest ratios: jpeg2000 1.10, dnxhd 1.10, pcx 1.10, dvvideo 1.09, msmpeg4 1.09, vc2 1.08, mpeg4 1.08, msmpeg4v2 1.08.

## Threads

Measured 2026-12-24, before the latest speed work. Wall time, port / C, with the same number of threads (`tools/bench-threads.sh`).

| Decoder | 1 thread | 2 threads | 4 threads |
|---|---|---|---|
| VVC | 1.32 | 1.15 | 1.44 |
| H.264 | 1.26 | 1.10 | 0.79 |
| HEVC | 1.26 | 1.18 | 1.19 |
| MPEG-4 | 1.23 | 1.38 | 1.81 |
| VP9 | 1.14 | 1.22 | 1.26 |
| MPEG-2 | 1.08 | 0.97 | 1.04 |
| FFV1 | 0.90 | 0.95 | 1.04 |
| ProRes | 1.04 | 0.97 | 0.97 |
