# Filters implemented without the GPL code of FFmpeg

The filters in `src/FFmpeg.Filter/Independent` do what filters of the same name do that FFmpeg has under the GPL. They are not ports.
Whoever wrote them worked in a copy of the repository without the GPL files, and used only what the table lists for each filter: published
descriptions of the algorithm, FFmpeg's documentation (`doc/filters.texi`, `ffmpeg -h filter=NAME`), LGPL or permissively licensed code, and
the pictures that the C program makes from test pictures. They are LGPL-2.1-or-later like the rest of `FFmpeg.Filter`.

The versions in `FFmpeg.Filter.Gpl` are ports of the C code. `GplFilters.Register()` puts them in the place of these.

| Filter | Sources used | Compared with C |
|---|---|---|
| boxblur | `doc/filters.texi`; `libavfilter/boxblur.c` (LGPL) for the radius expressions; definition of the box mean. Rounding and edges measured | Identical in 8 to 16 bit planar, alpha and grey formats. Not in the 15 semi-planar formats (nv12, p010 ...): the program blurs half of each interleaved chroma row and mixes U with V; here both components are blurred, luma is identical |
| eq | `doc/filters.texi`; the contrast, brightness, gamma formulas. Brightness slope 511/200 and table rounding measured. The number was first suspected from a vague recollection of the program's source; a scan over slopes then left only [2.55497, 2.55556) | Identical, all formats |
| colormatrix | ITU-R BT.601, BT.709, BT.2020, SMPTE 240M, 47 CFR 73.682 (luma coefficients). Precision and rounding measured | Identical, all formats |
| histeq | Histogram equalisation (Gonzalez and Woods). Luma weights 55, 182, 19 of 256: the first guess, perhaps a recollection of the program's source; checked by a search over all 32896 triples that sum to 256, of which it alone reproduces the pictures. Curve, blend and range of the random values measured | Identical with `antibanding=none`, except pictures so large (3840x2160) that the program overflows 32 bits (max 26). `weak` and `strong` draw from the same ranges, but the random generator of the program is unknown: 27.9 to 62.5 dB and 23.7 to 57.3 dB on four clips, largest difference 6 to 72 (255 where dark values wrap around). Mean difference below 0.03 at the default strength |
| blackframe | `doc/filters.texi`; counting | Identical metadata, messages and pictures |
| cropdetect | `doc/filters.texi`; Canny (1986) by way of `libavfilter/edge_common.c` (LGPL); `libavutil/motion_vector.h`. Border rules, the median of the last 15 results and the treatment of vectors measured | `mode=black`: identical. `mode=mvedges`: identical for planar formats and as long as every frame has motion vectors; after a frame without them the program uses uninitialised memory. Packed RGB differs (4 of 15 frames tested) |
| delogo | `doc/filters.texi`; inverse distance weighting (Shepard 1968). Weights and rounding measured | Identical, all formats |
| perspective | Heckbert (1989) for the projective mapping; Keys (1981) for cubic convolution. Precision and the parameter -0.6 measured | Identical, all formats |
| stereo3d | `doc/filters.texi`, `libavutil/stereo3d.h`; Dubois (ICASSP 2001) and the published matrices; BT.601 for grey; HDMI 1.4a frame packing. Sizes, times and two factors that are off by one measured | 740 combinations of layouts and formats compared, 714 with identical pictures and times. In the other 26 the program exchanges the eyes for `irr` to `ml`/`mr`, for `icl` to `icr` and for `icr` to two-picture layouts, although it does not do so for other layouts; exchanges red and blue of bgr24 anaglyphs; gives a wrong picture for `icl`/`icr` to `al`/`ar`, and the first `al`/`ar` frame made from half-size layouts an old aspect ratio. Here these follow the documentation |
| interlace, tinterlace | `doc/filters.texi`; `libavfilter/vulkan/interlace.comp.glsl` (LGPL) for the low-pass kernels. Timing and flags measured | Identical, all formats |
| repeatfields | `repeat_first_field` in ITU-T H.262. Order of the frames and messages measured | Identical, also on 24 random MPEG-2 streams. When a plane has an odd number of rows, the program repeats an old last row; here it is the right one |
| phase | `doc/filters.texi`. The comparison of the fields measured | Identical up to 14 bits. With 16-bit formats the program makes other choices (on three of three clips with `phase=u`) than for the same pictures with 14 bits, probably an overflow; here both are the same |
| mptestsrc | `doc/filters.texi`; the 8x8 inverse DCT of ITU-T H.262. The layout of the patterns was read from the pictures | Identical, all tests |
| perlin | Port of `libavfilter/vsrc_perlin.c` (LGPL); the noise from K. Perlin, "Improving Noise" (SIGGRAPH 2002), with its permutation. How a seed becomes a permutation was recovered from the debug messages | Identical for `random_mode=ken` and `seed` |
| codecview | Port of `libavfilter/vf_codecview.c` (LGPL); `libavutil/video_enc_params.h` for the quantisers. The scale of each codec measured | Identical on MPEG-2, MPEG-4 and H.264 streams where the decoder of the program attaches the side data (it has none for some P frames of MPEG-2) |
