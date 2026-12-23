# Port status

Legend: [x] done and validated against the reference · [~] partial (see note) · [ ] not started

## Foundation
- [x] CI definitions disabled, solution layout, compiler-enforced no-unsafe rules
- [x] Reference build, compare/bench/FATE scripts, xUnit harness against the C binary
- [x] Rational, Frame/Packet pools, PixelFormats, ChannelLayout, CRC/Adler, BitReader/Writer, Vlc, Golomb
- [x] framecrc/framemd5/md5/crc/null/rawvideo muxers, yuv4mpeg demuxer, `ffmpeg-net` CLI

## Wave 1 (in progress, one agent each)
- [ ] Lossless audio: FLAC, ALAC, WavPack, TTA
- [ ] PCM/ADPCM, WAV/AIFF/AU/CAF, SwResample
- [ ] Transforms (FFT/MDCT/DCT), AAC, MP1/2/3
- [ ] MPEG-1/2 video, IDCT, MPEG-PS/TS
- [ ] H.264
- [ ] PNG, BMP, PNM, GIF, MJPEG, image2
- [ ] FFV1, HuffYUV, UtVideo, AVI
- [ ] MOV/MP4, Matroska, generic demux layer
- [ ] SwScale and video filters

## Wave 2
- [ ] AC-3/E-AC-3, Vorbis, Opus, Ogg
- [ ] MPEG-4 Part 2/H.263, HEVC, VP8, VP9, ProRes
- [ ] FLV, IVF, subtitles
- [ ] Filter graph + SwScale/SwResample wired into `ffmpeg-net`, ffprobe equivalent

## Out of scope for now
Hardware acceleration, devices, network protocols, wrappers around external libraries (libx264 ...), remaining codecs.
