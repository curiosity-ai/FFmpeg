# Measured speed

CPU time of the port divided by that of the C build with its assembly, one thread each, after warm-up (no JIT time). Target: at most 2.0.
Measured 2026-12-24 on a quiet machine: Intel Xeon, 4 CPUs at 2.7 GHz, .NET 11.0.1. The second ratio is the port limited to AVX2 against the
same C build. Reproduce with `tools/perf-report.sh`; ratios of tests that take only a few dozen milliseconds are rough.

| Test | C ms | C# ms | Ratio | Ratio without AVX-512 |
|---|---|---|---|---|
| h264 decode | 290 | 360 | 1.24 | 1.25 |
| h264-10bit decode | 283 | 356 | 1.26 | 1.27 |
| hevc decode | 232 | 288 | 1.24 | 1.24 |
| hevc-10bit decode | 186 | 227 | 1.22 | 1.24 |
| vp8 decode | 123 | 134 | 1.09 | 1.07 |
| vp9 decode | 184 | 209 | 1.14 | 1.16 |
| theora decode | 97 | 104 | 1.07 | 1.04 |
| mpeg2 decode | 112 | 114 | 1.02 | 1.04 |
| mpeg4 decode | 114 | 132 | 1.16 | 1.18 |
| mjpeg decode | 151 | 119 | 0.79 | 0.80 |
| prores decode | 216 | 222 | 1.03 | 1.03 |
| dnxhd decode | 355 | 365 | 1.03 | 1.08 |
| ffv1 decode | 680 | 610 | 0.90 | 0.90 |
| huffyuv decode | 453 | 424 | 0.94 | 0.93 |
| utvideo decode | 227 | 233 | 1.03 | 1.05 |
| png decode | 383 | 314 | 0.82 | 0.79 |
| flac decode | 774 | 357 | 0.46 | 0.46 |
| alac decode | 1606 | 877 | 0.55 | 0.55 |
| wavpack decode | 742 | 418 | 0.56 | 0.57 |
| tta decode | 544 | 508 | 0.93 | 0.94 |
| aac decode | 604 | 139 | 0.23 | 0.24 |
| mp3 decode | 1426 | 433 | 0.30 | 0.33 |
| ac3 decode | 950 | 314 | 0.33 | 0.34 |
| vorbis decode | 1451 | 356 | 0.25 | 0.25 |
| opus decode | 2124 | 953 | 0.45 | 0.44 |
| vvc decode | 960 | 1176 | 1.23 | 1.55 |
| vc1 decode | 296 | 458 | 1.55 | 1.54 |
| rv40 decode | 310 | 424 | 1.37 | 1.36 |
| vp6 decode | 199 | 130 | 0.65 | 0.63 |
| snow decode | 87 | 92 | 1.06 | 1.03 |
| ffv1 encode | 1145 | 1362 | 1.19 | 1.22 |
| huffyuv encode | 209 | 278 | 1.33 | 1.33 |
| utvideo encode | 172 | 204 | 1.19 | 1.20 |
| mjpeg encode | 343 | 289 | 0.84 | 0.84 |
| prores encode | 561 | 416 | 0.74 | 0.73 |
| png encode | 1859 | 593 | 0.32 | 0.32 |
| flac encode | 105 | 79 | 0.75 | 0.76 |
| alac encode | 218 | 189 | 0.87 | 0.86 |
| aac encode | 819 | 492 | 0.60 | 0.60 |
| ac3 encode | 145 | 109 | 0.75 | 0.81 |
| eac3 encode | 139 | 108 | 0.78 | 0.78 |
| mpeg4 encode | 219 | 294 | 1.34 | 1.28 |
| mpeg2 encode | 252 | 381 | 1.51 | 1.50 |
| dnxhd encode | 1397 | 1576 | 1.13 | 1.09 |
| scale down | 46 | 43 | 0.94 | 0.99 |
| scale up 1080p | 123 | 123 | 1.00 | 1.13 |
| scale up 4K | 219 | 183 | 0.83 | 0.88 |
| scale 10 bit | 51 | 54 | 1.06 | 1.03 |
| yuv to rgb24 | 91 | 78 | 0.85 | 0.79 |
| rgb round trip | 158 | 128 | 0.81 | 0.82 |
| filter yadif | 127 | 139 | 1.09 | 1.10 |
| filter transpose | 55 | 65 | 1.18 | 1.13 |
| filter overlay | 88 | 79 | 0.90 | 0.82 |
| aresample | 57 | 59 | 1.04 | 1.00 |
| remux mp4 to mkv | 249 | 178 | 0.72 | 0.71 |
| lscr decode | 180 | 216 | 1.20 | 1.15 |
| als decode | 182 | 194 | 1.07 | 1.07 |
| dst decode | 10 | 12 | 1.17 | 1.19 |
| filter atadenoise | 117 | 98 | 0.84 | 0.83 |
| filter bm3d | 11975 | 2608 | 0.22 | 0.21 |
| filter colorcorrect | 37 | 27 | 0.72 | 0.72 |
| filter displace | 88 | 56 | 0.64 | 0.66 |
| filter deblock | 76 | 108 | 1.42 | 1.43 |
| filter histogram | 53 | 40 | 0.76 | 0.82 |
| filter nlmeans | 11278 | 10108 | 0.90 | 0.92 |
| filter hqdn3d | 139 | 150 | 1.08 | 1.09 |
| filter gblur | 83 | 79 | 0.96 | 1.04 |
| filter unsharp | 143 | 56 | 0.39 | 0.38 |
| filter bwdif | 38 | 38 | 0.99 | 1.10 |
| filter eq | 29 | 21 | 0.73 | 0.70 |
| filter curves | 79 | 71 | 0.90 | 0.91 |
| filter rotate | 278 | 176 | 0.63 | 0.64 |
| filter minterpolate | 56 | 23 | 0.41 | 0.39 |
| float gbrap to yuv | 278 | 353 | 1.27 | 1.37 |
| 10 bit to float | 246 | 248 | 1.01 | 1.04 |
| filter adecorrelate | 130 | 183 | 1.41 | 1.45 |
| filter loudnorm | 1211 | 706 | 0.58 | 0.62 |
| filter equalizer | 52 | 50 | 0.97 | 0.96 |
| filter acompressor | 105 | 107 | 1.02 | 1.03 |
| filter atempo | 94 | 126 | 1.34 | 1.34 |
| filter afftdn | 411 | 437 | 1.06 | 1.07 |
| filter dynaudnorm | 53 | 68 | 1.28 | 1.37 |
| opus encode | 1718 | 2624 | 1.53 | 1.56 |
| vorbis encode | 934 | 445 | 0.48 | 0.50 |
| aptx_hd encode | 481 | 723 | 1.50 | 1.50 |
| exr encode | 93 | 82 | 0.88 | 0.85 |
| tiff encode | 128 | 236 | 1.85 | 1.79 |
| filter deband (measured separately) | | | 1.00 | 1.23 |
| dirac decode (measured separately) | | | 1.85 | 1.82 |
| roq decode (measured separately) | | | 1.31 | 1.22 |
| escape124 decode (measured separately) | | | 1.42 | 1.33 |
| bayer to rgb24 (measured separately) | | | 0.82 | 0.85 |

## Threads

Wall time, port / C, with the same number of threads (`tools/bench-threads.sh`).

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

## Filters

305 filters with one input and one output, with default options wherever these work, with AVX-512 and on a machine running two or three
measurements at once: 254 are at least as fast as C. Slowest: apad 3.34, mcdeint 1.87, fftdnoiz 1.65, speechnorm 1.60, aexciter 1.59, zoompan 1.58, virtualbass 1.57, tonemap 1.56, vectorscope 1.51, replaygain 1.51.
Filters that need options, several inputs or a special source are only covered by the table above and by single measurements during development.
