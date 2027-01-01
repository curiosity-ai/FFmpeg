#!/usr/bin/env bash
# Regenerates *.g.cs tables from the reference build (run tools/build-reference.sh first).
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"; dn="$here/../.."; root="$dn/.."; ref="$dn/artifacts/reference"
gcc -O1 -I"$root" -I"$ref" "$here/gen_tables.c" -o "$ref/gen_tables" "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread
"$ref/gen_tables" pixfmt > "$dn/src/SharpFF.Util/PixelFormat.g.cs"
"$ref/gen_tables" codec  > "$dn/src/SharpFF.Codec/CodecId.g.cs"
"$ref/gen_tables" chlayout > "$dn/src/SharpFF.Util/ChannelLayout.g.cs"
# Generators that include .c files of the library: their copies of the public symbols replace those of the archive.
gen() { gcc -O1 -w -I"$root" -I"$ref" -Wl,--allow-multiple-definition "$here/$1.c" -o "$ref/$1" "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread; "$ref/$1" > "$dn/src/${3:-SharpFF.Codec}/$2"; }
gen gen_mpa_tables MpegAudio/MpaTables.g.cs
gen gen_aac_tables Aac/AacTables.g.cs
gen gen_sbr_tables SbrTables.g.cs SharpFF.Codec.Aac
gen gen_aacenc_tables AacEncTables.g.cs SharpFF.Codec.Aac
gen gen_usac_tables UsacTables.g.cs SharpFF.Codec.Aac
gen gen_vorbis_tables Vorbis/VorbisTables.g.cs
gen gen_ac3_tables Ac3/Ac3Tables.g.cs
gen gen_opus_tables Opus/OpusTables.g.cs
gen gen_vp8_tables Vpx/Vp8Tables.g.cs
gen gen_vp9_tables Vp9Tables.g.cs SharpFF.Codec.Vp9
gen gen_vp3_tables Vpx/Vp3Tables.g.cs
python3 -I "$here/hevc_tables.py" "$root" > "$dn/src/SharpFF.Codec.Hevc/HevcTables.g.cs"
python3 -I "$here/hevc_tables.py" "$root" scans > "$dn/src/SharpFF.Codec/Hevc/HevcScans.g.cs"
gen gen_mpeg4_tables Mpeg4/Mpeg4Tables.g.cs
gen gen_mpegenc_tables MpegEncode/MpegEncTables.g.cs
gen gen_dnxhd_tables Dnxhd/DnxhdTables.g.cs
gen gen_dv_tables Dv/DvTables.g.cs
gen gen_dvenc_tables Dv/DvEncTables.g.cs
gen gen_snow_tables Snow/SnowTables.g.cs
gen gen_svq1enc_tables Svq1/Svq1EncTables.g.cs
gen gen_canopus_tables MiscVideo/CanopusTables.g.cs
python3 "$here/audio_tables.py" "$root" "$ref" "$dn"
gcc -O1 -w -I"$root" -I"$ref" "$here/gen_probe_tables.c" -o "$ref/gen_probe_tables" "$ref"/libavformat/libavformat.a "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread
"$ref/gen_probe_tables" > "$dn/src/SharpFF.Transcode/ProbeTables.g.cs"
python3 -I "$here/probe_sections.py" "$root" > "$dn/src/SharpFF.Tool/ProbeSections.g.cs"
python3 -I "$here/filter_tables.py" "$root" > "$ref/gen_filter_tables.c"
gcc -O1 -w -I"$root" -I"$ref" "$ref/gen_filter_tables.c" -o "$ref/gen_filter_tables" "$ref"/libavfilter/libavfilter.a "$ref"/libswscale/libswscale.a "$ref"/libavformat/libavformat.a "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread -latomic
"$ref/gen_filter_tables" > "$dn/src/SharpFF.Filter/Core/FilterTables.g.cs"
"$ref/gen_filter_tables" gpl > "$dn/src/SharpFF.Filter.Gpl/GplFilterTables.g.cs"
python3 -I "$here/tiff_geo_tables.py" "$root" > "$dn/src/SharpFF.Codec/Images/TiffGeoTables.g.cs"
python3 -I "$here/hdcd_tables.py" "$root" > "$dn/src/SharpFF.Filter/Audio/HdcdTables.g.cs"
python3 -I "$here/wavelet_tables.py" "$root" > "$dn/src/SharpFF.Filter/Audio/WaveletTables.g.cs"
python3 -I "$here/spectrum_colors.py" "$root" > "$dn/src/SharpFF.Filter/Show/SpectrumColors.g.cs"
gcc -O1 -w -I"$root" -I"$ref" "$here/gen_av_options.c" -o "$ref/gen_av_options" "$ref"/libavformat/libavformat.a "$ref"/libavcodec/libavcodec.a "$ref"/libswresample/libswresample.a "$ref"/libavutil/libavutil.a -lm -lz -lpthread
"$ref/gen_av_options" > "$dn/src/SharpFF.Transcode/AvOptions.g.cs"
python3 -I "$here/option_limits.py" "$ref/ffmpeg" "$dn/src/SharpFF.Format/Core/OptionLimits.g.cs"
