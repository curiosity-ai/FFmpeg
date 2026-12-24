# Filters implemented without the GPL code of FFmpeg

The filters in `src/FFmpeg.Filter/Independent` do what filters of the same name do that FFmpeg has under the GPL. They are not ports.
Whoever wrote them worked in a copy of the repository without the GPL files, and used only what the table lists for each filter: published
descriptions of the algorithm, FFmpeg's documentation (`doc/filters.texi`, `ffmpeg -h filter=NAME`), LGPL or permissively licensed code, and
the pictures that the C program makes from test pictures. They are LGPL-2.1-or-later like the rest of `FFmpeg.Filter`.

The versions in `FFmpeg.Filter.Gpl` are ports of the C code. `GplFilters.Register()` puts them in the place of these.

| Filter | Sources used | Compared with C |
|---|---|---|
