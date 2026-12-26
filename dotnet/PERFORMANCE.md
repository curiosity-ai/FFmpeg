# Measured speed

CPU time of the port divided by that of the C build with its assembly, one thread each, after warm-up (no JIT time). Target: at most 1.15.
Measured 2026-12-25 and 26 on a quiet machine: Intel Xeon, 4 CPUs at 2.7 GHz, .NET 11.0.1. The second ratio is the port limited to AVX2 against the
same C build. Reproduce with `tools/perf-report.sh`; ratios of tests that take only a few dozen milliseconds are rough.

| Test | C ms | C# ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|---|
| h264 decode | 295 | 280 | 0.95 | 0.98 |
| h264-10bit decode | 290 | 267 | 0.92 | 0.93 |
| hevc decode | 234 | 236 | 1.01 | 1.02 |
| hevc-10bit decode | 193 | 204 | 1.06 | 1.02 |
| vp8 decode | 123 | 112 | 0.91 | 0.93 |
| vp9 decode | 187 | 167 | 0.89 | 0.90 |
| theora decode | 99 | 102 | 1.03 | 1.06 |
| mpeg2 decode | 111 | 110 | 0.99 | 1.03 |
| mpeg4 decode | 114 | 123 | 1.08 | 1.08 |
| mjpeg decode | 151 | 117 | 0.77 | 0.80 |
| prores decode | 215 | 219 | 1.02 | 1.02 |
| dnxhd decode | 356 | 355 | 1.00 | 1.02 |
| ffv1 decode | 684 | 604 | 0.88 | 0.91 |
| huffyuv decode | 457 | 421 | 0.92 | 0.94 |
| utvideo decode | 227 | 150 | 0.66 | 0.67 |
| png decode | 386 | 314 | 0.81 | 0.79 |
| flac decode | 809 | 354 | 0.44 | 0.51 |
| alac decode | 1623 | 872 | 0.54 | 0.57 |
| wavpack decode | 749 | 417 | 0.56 | 0.59 |
| tta decode | 546 | 512 | 0.94 | 0.94 |
| aac decode | 598 | 137 | 0.23 | 0.26 |
| mp3 decode | 1439 | 448 | 0.31 | 0.33 |
| ac3 decode | 941 | 312 | 0.33 | 0.35 |
| vorbis decode | 1441 | 357 | 0.25 | 0.29 |
| opus decode | 2093 | 938 | 0.45 | 0.50 |
| vvc decode | 925 | 882 | 0.95 | 1.03 |
| vc1 decode | 297 | 301 | 1.01 | 1.03 |
| rv40 decode | 306 | 317 | 1.04 | 1.05 |
| vp6 decode | 196 | 118 | 0.60 | 0.71 |
| snow decode | 89 | 89 | 1.00 | 0.99 |
| ffv1 encode | 1151 | 922 | 0.80 | 0.80 |
| huffyuv encode | 213 | 132 | 0.62 | 0.59 |
| utvideo encode | 179 | 128 | 0.71 | 0.73 |
| mjpeg encode | 345 | 271 | 0.78 | 0.77 |
| prores encode | 561 | 403 | 0.72 | 0.72 |
| png encode | 1865 | 598 | 0.32 | 0.32 |
| flac encode | 130 | 78 | 0.60 | 0.63 |
| alac encode | 242 | 191 | 0.79 | 0.79 |
| aac encode | 851 | 490 | 0.58 | 0.58 |
| ac3 encode | 169 | 108 | 0.64 | 0.65 |
| eac3 encode | 171 | 108 | 0.63 | 0.70 |
| mpeg4 encode | 228 | 215 | 0.94 | 0.92 |
| mpeg2 encode | 261 | 269 | 1.03 | 1.06 |
| dnxhd encode | 1409 | 1543 | 1.10 | 1.02 |
| scale down | 53 | 41 | 0.77 | 0.83 |
| scale up 1080p | 137 | 125 | 0.91 | 1.01 |
| scale up 4K | 244 | 198 | 0.81 | 0.79 |
| scale 10 bit | 65 | 45 | 0.69 | 0.80 |
| yuv to rgb24 | 97 | 71 | 0.74 | 0.74 |
| rgb round trip | 168 | 133 | 0.79 | 0.79 |
| filter yadif | 139 | 138 | 0.99 | 1.05 |
| filter transpose | 68 | 47 | 0.69 | 0.69 |
| filter overlay | 109 | 76 | 0.70 | 0.64 |
| aresample | 82 | 61 | 0.74 | 0.73 |
| remux mp4 to mkv | 305 | 191 | 0.63 | 0.59 |
| dirac decode | 53 | 55 | 1.04 | 1.05 |
| roq decode | 29 | 19 | 0.67 | 0.68 |
| lscr decode | 182 | 153 | 0.84 | 0.80 |
| escape124 decode | 12 | 7 | 0.58 | 0.64 |
| als decode | 184 | 118 | 0.64 | 0.64 |
| dst decode | 11 | 8 | 0.70 | 0.77 |
| filter atadenoise | 133 | 89 | 0.67 | 0.70 |
| filter bm3d | 11984 | 2714 | 0.23 | 0.21 |
| filter colorcorrect | 45 | 30 | 0.68 | 0.69 |
| filter displace | 103 | 53 | 0.51 | 0.55 |
| filter deblock | 86 | 36 | 0.42 | 0.42 |
| filter deband | 202 | 192 | 0.95 | 0.96 |
| filter histogram | 59 | 39 | 0.65 | 0.67 |
| filter nlmeans | 2395 | 2322 | 0.97 | 0.99 |
| filter hqdn3d | 145 | 152 | 1.05 | 1.02 |
| filter gblur | 91 | 76 | 0.84 | 0.94 |
| filter unsharp | 147 | 55 | 0.38 | 0.35 |
| filter bwdif | 43 | 32 | 0.75 | 0.78 |
| filter eq | 38 | 22 | 0.57 | 0.63 |
| filter curves | 87 | 69 | 0.80 | 0.83 |
| filter rotate | 283 | 176 | 0.62 | 0.61 |
| filter minterpolate | 63 | 24 | 0.38 | 0.38 |
| bayer to rgb24 | 127 | 90 | 0.71 | 0.77 |
| float gbrap to yuv | 283 | 230 | 0.81 | 1.03 |
| 10 bit to float | 260 | 244 | 0.94 | 0.94 |
| filter adecorrelate | 144 | 126 | 0.87 | 0.82 |
| filter loudnorm | 1283 | 695 | 0.54 | 0.61 |
| filter equalizer | 68 | 49 | 0.72 | 0.68 |
| filter acompressor | 126 | 108 | 0.85 | 0.84 |
| filter atempo | 107 | 87 | 0.81 | 0.76 |
| filter afftdn | 419 | 233 | 0.56 | 0.54 |
| filter dynaudnorm | 79 | 70 | 0.88 | 0.97 |
| opus encode | 1738 | 950 | 0.55 | 0.56 |
| vorbis encode | 972 | 411 | 0.42 | 0.43 |
| aptx_hd encode | 508 | 370 | 0.73 | 0.73 |
| exr encode | 103 | 63 | 0.62 | 0.67 |
| tiff encode | 132 | 34 | 0.26 | 0.27 |

## Real clips of the main video codecs

The samples that take C longest, each opened as often as needed for about 0.4 s of C time. One table row above can hide a slow code path, these
are meant to find them. Short clips are opened up to 20 times in one run. The port does not decode a picture while probing VVC, C does; ratios far
below 1 of such clips come from that. Single measurements vary by about 0.05, clips limited by memory speed by more. Bold: above 1.15.

| Clip | C ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|
| h264: mov/buck480p30_na.mp4 | 3820 | 0.94 | 0.94 |
| h264: h264/h264refframeregression.mp4 | 1785 | 1.08 | 1.07 |
| h264: h264/twofields_packet.mp4 | 1089 | 1.09 | 1.06 |
| h264: h264/unescaped_extradata.mp4 | 634 | 0.86 | 0.87 |
| h264: h264/extreme-plane-pred.h264 | 853 | 0.86 | 0.86 |
| h264: h264/test-4867.flv | 792 | 0.69 | 0.69 |
| h264: h264/wwwq_cut.mp4 | 627 | 1.13 | 1.13 |
| h264: mkv/spherical.mkv | 666 | 0.64 | 0.56 |
| h264: mov/spherical.mov | 606 | 0.64 | 0.82 |
| h264: h264/bbc2.sample.h264 | 646 | **1.18** | **1.21** |
| h264: filter/242_4.mkv | 461 | 1.08 | 1.11 |
| h264: mov/mp4-init-nonkeyframe.mp4 | 564 | 1.11 | **1.16** |
| h264: nellymoser/nellymoser-discont.flv | 500 | 0.97 | 0.97 |
| h264: h264/crew_cif_timecode-2.h264 | 504 | 1.01 | 1.02 |
| h264: flv/multitrack.flv | 459 | 1.08 | 1.07 |
| h264: flv/Enigma_Principles_of_Lust-part.flv | 506 | 0.90 | 0.91 |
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
| vvc: vvc-conformance/10b422_L_5.bit | 603 | 0.82 | 0.83 |
| vvc: vvc-conformance/ACT_A_3.bit | 988 | 0.94 | 0.96 |
| vvc: vvc-conformance/APSALF_A_2.bit | 601 | 0.66 | 0.67 |
| vvc: vvc-conformance/APSLMCS_D_1.bit | 512 | 0.93 | 0.90 |
| vvc: vvc-conformance/APSMULT_A_4.bit | 456 | 1.02 | 1.00 |
| vvc: vvc-conformance/AUD_A_3.bit | 596 | 0.97 | 1.00 |
| vvc: vvc-conformance/BOUNDARY_A_3.bit | 938 | 0.98 | 1.08 |
| vvc: vvc-conformance/BUMP_A_2.bit | 723 | 0.81 | 0.81 |
| vvc: vvc-conformance/CROP_B_4.bit | 2083 | 0.90 | 0.91 |
| vvc: vvc-conformance/CodingToolsSets_A_2.bit | 257 | 0.40 | 0.37 |
| vvc: vvc-conformance/DCI_A_3.bit | 378 | 0.41 | 0.39 |
| vvc: vvc-conformance/FIELD_A_4.bit | 573 | 0.84 | 0.92 |
| vvc: vvc-conformance/GDR_B_2.bit | 510 | 1.10 | 1.14 |
| vvc: vvc-conformance/HRD_A_3.bit | 528 | 0.99 | 0.91 |
| vvc: vvc-conformance/IBC_B_Tencent_2.bit | 375 | 0.66 | 0.74 |
| vvc: vvc-conformance/PHSH_B_1.bit | 408 | 0.69 | 0.60 |
| vvc: vvc-conformance/POC_A_1.bit | 490 | 0.85 | 0.86 |
| vvc: vvc-conformance/PPS_B_1.bit | 582 | 1.02 | 1.06 |
| vvc: vvc-conformance/RAP_A_1.bit | 318 | 0.69 | 0.74 |
| vvc: vvc-conformance/RPR_A_4.bit | 538 | 0.71 | 0.76 |
| vvc: vvc-conformance/SAO_A_3.bit | 1025 | 0.94 | 1.02 |
| vvc: vvc-conformance/SCALING_A_1.bit | 567 | 0.98 | 0.96 |
| vvc: vvc-conformance/SLICES_A_3.bit | 625 | 0.79 | 0.79 |
| vvc: vvc-conformance/SPS_B_1.bit | 610 | 1.04 | 1.08 |
| vvc: vvc-conformance/STILL_B_1.bit | 451 | 0.58 | 0.62 |
| vvc: vvc-conformance/SUBPIC_A_3.bit | 474 | 0.68 | 0.63 |
| vvc: vvc-conformance/SUBPIC_C_ERICSSON_1.bit | 512 | 0.88 | 0.88 |
| vvc: vvc-conformance/TILE_A_2.bit | 558 | 0.75 | 0.75 |
| vvc: vvc-conformance/WPP_A_3.bit | 658 | 0.99 | 0.98 |
| vvc: vvc-conformance/WP_A_3.bit | 581 | 0.75 | 0.77 |
| vvc: vvc-conformance/WRAP_A_4.bit | 650 | 0.77 | 0.75 |

## Every decoder

`tools/decoder-speed.sh`, two measurements at a time, with AVX-512: 308 decoders with a sample, 287 of them at least as fast as C, 2 above 1.15.
Highest ratios: hevc 1.24, vp8 1.21, tiertexseqvideo 1.10, cavs 1.09, vp9 1.08, hq_hqa 1.08, tiff 1.08, vc1 1.07. The HEVC clip (dv84.mov) and the VP8 clip (frame_size_change.webm) are at 1.12 and 1.05 since the last fixes.

## Every encoder

`tools/encoder-speed.sh`, two measurements at a time, with AVX-512: 166 encoders, 152 of them at least as fast as C, 0 above 1.15.
Highest ratios: jpeg2000 1.10, dnxhd 1.10, pcx 1.10, dvvideo 1.09, msmpeg4 1.09, vc2 1.08, mpeg4 1.08, msmpeg4v2 1.08.

## Filters

`tools/filter-speed.sh`, default options, two measurements at a time, with AVX-512: 302 filters with one input and one output, 281 of them
at least as fast as C, 0 above 1.15. Highest ratios: pad 1.13, pixelize 1.12, noise 1.11, shufflepixels 1.10, hqdn3d 1.10, readeia608 1.10, blurdetect 1.09, surround 1.06.
Of 44 filter options and pixel format conversions timed separately, one is above 1.15: colorchannelmixer on rgb48, 1.20 (1.22 without AVX-512).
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
