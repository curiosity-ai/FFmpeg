// Port of libavcodec/vvc/itx_1d.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class Vvc
{
    /// <summary>transmatrix[2][2] = { { a, a }, { a, -a }, }</summary>
    internal static void VvcInvDct2_2(HPtr<int> coeffs, int stride, ulong nz)
    {
        int a = 64;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];

        coeffs[0 * stride] = a * (x0 + x1);
        coeffs[1 * stride] = a * (x0 - x1);
    }

    /// <summary>transmatrix[4][4] = { { a, a, a, a}, { b, c, -c, -b}, { a, -a, -a, a}, { c, -b, b, -c}, }</summary>
    internal static void VvcInvDct2_4(HPtr<int> coeffs, int stride, ulong nz)
    {
        int a = 64, b = 83, c = 36;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];
        int x2 = coeffs[2 * stride], x3 = coeffs[3 * stride];
        Span<int> e = [a * (x0 + (nz > 2UL ? x2 : 0)), a * (x0 + (nz > 2UL ? -x2 : 0))];
        Span<int> o = [b * x1 + (nz > 2UL ? c * x3 : 0), c * x1 + (nz > 2UL ? -b * x3 : 0)];

        coeffs[0 * stride] = e[0] + o[0];
        coeffs[1 * stride] = e[1] + o[1];
        coeffs[2 * stride] = e[1] - o[1];
        coeffs[3 * stride] = e[0] - o[0];
    }

    /// <summary>
    /// transmatrix[8][8] = { { a, a, a, a, a, a, a, a}, { d, e, f, g, -g, -f, -e, -d}, { b, c, -c, -b, -b, -c, c, b}, { e, -g, -d,
    /// -f, f, d, g, -e}, { a, -a, -a, a, a, -a, -a, a}, { f, -d, g, e, -e, -g, d, -f}, { c, -b, b, -c, -c, b, -b, c}, { g, -f, e, -d,
    /// d, -e, f, -g}, }
    /// </summary>
    internal static void VvcInvDct2_8(HPtr<int> coeffs, int stride, ulong nz)
    {
        int a = 64, b = 83, c = 36, d = 89, e = 75, f = 50, g = 18;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];
        int x2 = coeffs[2 * stride], x3 = coeffs[3 * stride];
        int x4 = coeffs[4 * stride], x5 = coeffs[5 * stride];
        int x6 = coeffs[6 * stride], x7 = coeffs[7 * stride];
        Span<int> ee = [a * (x0 + (nz > 4UL ? x4 : 0)), a * (x0 + (nz > 4UL ? -x4 : 0))];
        Span<int> eo = [(nz > 2UL ? b * x2 : 0) + (nz > 4UL ? c * x6 : 0), (nz > 2UL ? c * x2 : 0) + (nz > 4UL ? -b * x6 : 0)];
        Span<int> e2 = [ee[0] + eo[0], ee[1] + eo[1], ee[1] - eo[1], ee[0] - eo[0]];
        Span<int> o = [d * x1 + (nz > 2UL ? e * x3 : 0) + (nz > 4UL ? f * x5 + g * x7 : 0), e * x1 + (nz > 2UL ? -g * x3 : 0) + (nz > 4UL ? -d * x5 - f * x7 : 0), f * x1 + (nz > 2UL ? -d * x3 : 0) + (nz > 4UL ? g * x5 + e * x7 : 0), g * x1 + (nz > 2UL ? -f * x3 : 0) + (nz > 4UL ? e * x5 - d * x7 : 0)];

        coeffs[0 * stride] = e2[0] + o[0];
        coeffs[1 * stride] = e2[1] + o[1];
        coeffs[2 * stride] = e2[2] + o[2];
        coeffs[3 * stride] = e2[3] + o[3];
        coeffs[4 * stride] = e2[3] - o[3];
        coeffs[5 * stride] = e2[2] - o[2];
        coeffs[6 * stride] = e2[1] - o[1];
        coeffs[7 * stride] = e2[0] - o[0];
    }

    /// <summary>
    /// transmatrix[16][16] = { { a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a}, { h, i, j, k, l, m, n, o, -o, -n, -m, -l, -k, -j,
    /// -i, -h}, { d, e, f, g, -g, -f, -e, -d, -d, -e, -f, -g, g, f, e, d}, { i, l, o, -m, -j, -h, -k, -n, n, k, h, j, m, -o, -l, -i},
    /// { b, c, -c, -b, -b, -c, c, b, b, c, -c, -b, -b, -c, c, b}, { j, o, -k, -i, -n, l, h, m, -m, -h, -l, n, i, k, -o, -j}, { e, -g,
    /// -d, -f, f, d, g, -e, -e, g, d, f, -f, -d, -g, e}, { k, -m, -i, o, h, n, -j, -l, l, j, -n, -h, -o, i, m, -k}, { a, -a, -a, a,
    /// a, -a, -a, a, a, -a, -a, a, a, -a, -a, a}, { l, -j, -n, h, -o, -i, m, k, -k, -m, i, o, -h, n, j, -l}, { f, -d, g, e, -e, -g,
    /// d, -f, -f, d, -g, -e, e, g, -d, f}, { m, -h, l, n, -i, k, o, -j, j, -o, -k, i, -n, -l, h, -m}, { c, -b, b, -c, -c, b, -b, c,
    /// c, -b, b, -c, -c, b, -b, c}, { n, -k, h, -j, m, o, -l, i, -i, l, -o, -m, j, -h, k, -n}, { g, -f, e, -d, d, -e, f, -g, -g, f,
    /// -e, d, -d, e, -f, g}, { o, -n, m, -l, k, -j, i, -h, h, -i, j, -k, l, -m, n, -o}, }
    /// </summary>
    internal static void VvcInvDct2_16(HPtr<int> coeffs, int stride, ulong nz)
    {
        int a = 64, b = 83, c = 36, d = 89, e = 75, f = 50, g = 18, h = 90;
        int i = 87, j = 80, k = 70, l = 57, m = 43, n = 25, o = 9;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];
        int x2 = coeffs[2 * stride], x3 = coeffs[3 * stride];
        int x4 = coeffs[4 * stride], x5 = coeffs[5 * stride];
        int x6 = coeffs[6 * stride], x7 = coeffs[7 * stride];
        int x8 = coeffs[8 * stride], x9 = coeffs[9 * stride];
        int x10 = coeffs[10 * stride], x11 = coeffs[11 * stride];
        int x12 = coeffs[12 * stride], x13 = coeffs[13 * stride];
        int x14 = coeffs[14 * stride], x15 = coeffs[15 * stride];
        Span<int> eee = [a * (x0 + (nz > 8UL ? x8 : 0)), a * (x0 + (nz > 8UL ? -x8 : 0))];
        Span<int> eeo = [(nz > 4UL ? b * x4 : 0) + (nz > 8UL ? c * x12 : 0), (nz > 4UL ? c * x4 : 0) + (nz > 8UL ? -b * x12 : 0)];
        Span<int> ee = [eee[0] + eeo[0], eee[1] + eeo[1], eee[1] - eeo[1], eee[0] - eeo[0]];
        Span<int> eo = [(nz > 2UL ? d * x2 : 0) + (nz > 4UL ? e * x6 : 0) + (nz > 8UL ? f * x10 + g * x14 : 0), (nz > 2UL ? e * x2 : 0) + (nz > 4UL ? -g * x6 : 0) + (nz > 8UL ? -d * x10 - f * x14 : 0), (nz > 2UL ? f * x2 : 0) + (nz > 4UL ? -d * x6 : 0) + (nz > 8UL ? g * x10 + e * x14 : 0), (nz > 2UL ? g * x2 : 0) + (nz > 4UL ? -f * x6 : 0) + (nz > 8UL ? e * x10 - d * x14 : 0)];
        Span<int> e2 = [ee[0] + eo[0], ee[1] + eo[1], ee[2] + eo[2], ee[3] + eo[3], ee[3] - eo[3], ee[2] - eo[2], ee[1] - eo[1], ee[0] - eo[0]];
        Span<int> o2 = [h * x1 + (nz > 2UL ? i * x3 : 0) + (nz > 4UL ? j * x5 + k * x7 : 0) + (nz > 8UL ? l * x9 + m * x11 + n * x13 + o * x15 : 0), i * x1 + (nz > 2UL ? l * x3 : 0) + (nz > 4UL ? o * x5 - m * x7 : 0) + (nz > 8UL ? -j * x9 - h * x11 - k * x13 - n * x15 : 0), j * x1 + (nz > 2UL ? o * x3 : 0) + (nz > 4UL ? -k * x5 - i * x7 : 0) + (nz > 8UL ? -n * x9 + l * x11 + h * x13 + m * x15 : 0), k * x1 + (nz > 2UL ? -m * x3 : 0) + (nz > 4UL ? -i * x5 + o * x7 : 0) + (nz > 8UL ? h * x9 + n * x11 - j * x13 - l * x15 : 0), l * x1 + (nz > 2UL ? -j * x3 : 0) + (nz > 4UL ? -n * x5 + h * x7 : 0) + (nz > 8UL ? -o * x9 - i * x11 + m * x13 + k * x15 : 0), m * x1 + (nz > 2UL ? -h * x3 : 0) + (nz > 4UL ? l * x5 + n * x7 : 0) + (nz > 8UL ? -i * x9 + k * x11 + o * x13 - j * x15 : 0), n * x1 + (nz > 2UL ? -k * x3 : 0) + (nz > 4UL ? h * x5 - j * x7 : 0) + (nz > 8UL ? m * x9 + o * x11 - l * x13 + i * x15 : 0), o * x1 + (nz > 2UL ? -n * x3 : 0) + (nz > 4UL ? m * x5 - l * x7 : 0) + (nz > 8UL ? k * x9 - j * x11 + i * x13 - h * x15 : 0)];

        coeffs[0 * stride] = e2[0] + o2[0];
        coeffs[1 * stride] = e2[1] + o2[1];
        coeffs[2 * stride] = e2[2] + o2[2];
        coeffs[3 * stride] = e2[3] + o2[3];
        coeffs[4 * stride] = e2[4] + o2[4];
        coeffs[5 * stride] = e2[5] + o2[5];
        coeffs[6 * stride] = e2[6] + o2[6];
        coeffs[7 * stride] = e2[7] + o2[7];
        coeffs[8 * stride] = e2[7] - o2[7];
        coeffs[9 * stride] = e2[6] - o2[6];
        coeffs[10 * stride] = e2[5] - o2[5];
        coeffs[11 * stride] = e2[4] - o2[4];
        coeffs[12 * stride] = e2[3] - o2[3];
        coeffs[13 * stride] = e2[2] - o2[2];
        coeffs[14 * stride] = e2[1] - o2[1];
        coeffs[15 * stride] = e2[0] - o2[0];
    }

    /// <summary>
    /// transMatrix[32][32] = { { a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a, a}, {
    /// p, q, r, s, t, u, v, w, x, y, z, A, B, C, D, E, -E, -D, -C, -B, -A, -z, -y, -x, -w, -v, -u, -t, -s, -r, -q, -p}, { h, i, j, k,
    /// l, m, n, o, -o, -n, -m, -l, -k, -j, -i, -h, -h, -i, -j, -k, -l, -m, -n, -o, o, n, m, l, k, j, i, h}, { q, t, w, z, C, -E, -B,
    /// -y, -v, -s, -p, -r, -u, -x, -A, -D, D, A, x, u, r, p, s, v, y, B, E, -C, -z, -w, -t, -q}, { d, e, f, g, -g, -f, -e, -d, -d,
    /// -e, -f, -g, g, f, e, d, d, e, f, g, -g, -f, -e, -d, -d, -e, -f, -g, g, f, e, d}, { r, w, B, -D, -y, -t, -p, -u, -z, -E, A, v,
    /// q, s, x, C, -C, -x, -s, -q, -v, -A, E, z, u, p, t, y, D, -B, -w, -r}, { i, l, o, -m, -j, -h, -k, -n, n, k, h, j, m, -o, -l,
    /// -i, -i, -l, -o, m, j, h, k, n, -n, -k, -h, -j, -m, o, l, i}, { s, z, -D, -w, -p, -v, -C, A, t, r, y, -E, -x, -q, -u, -B, B, u,
    /// q, x, E, -y, -r, -t, -A, C, v, p, w, D, -z, -s}, { b, c, -c, -b, -b, -c, c, b, b, c, -c, -b, -b, -c, c, b, b, c, -c, -b, -b,
    /// -c, c, b, b, c, -c, -b, -b, -c, c, b}, { t, C, -y, -p, -x, D, u, s, B, -z, -q, -w, E, v, r, A, -A, -r, -v, -E, w, q, z, -B,
    /// -s, -u, -D, x, p, y, -C, -t}, { j, o, -k, -i, -n, l, h, m, -m, -h, -l, n, i, k, -o, -j, -j, -o, k, i, n, -l, -h, -m, m, h, l,
    /// -n, -i, -k, o, j}, { u, -E, -t, -v, D, s, w, -C, -r, -x, B, q, y, -A, -p, -z, z, p, A, -y, -q, -B, x, r, C, -w, -s, -D, v, t,
    /// E, -u}, { e, -g, -d, -f, f, d, g, -e, -e, g, d, f, -f, -d, -g, e, e, -g, -d, -f, f, d, g, -e, -e, g, d, f, -f, -d, -g, e}, {
    /// v, -B, -p, -C, u, w, -A, -q, -D, t, x, -z, -r, -E, s, y, -y, -s, E, r, z, -x, -t, D, q, A, -w, -u, C, p, B, -v}, { k, -m, -i,
    /// o, h, n, -j, -l, l, j, -n, -h, -o, i, m, -k, -k, m, i, -o, -h, -n, j, l, -l, -j, n, h, o, -i, -m, k}, { w, -y, -u, A, s, -C,
    /// -q, E, p, D, -r, -B, t, z, -v, -x, x, v, -z, -t, B, r, -D, -p, -E, q, C, -s, -A, u, y, -w}, { a, -a, -a, a, a, -a, -a, a, a,
    /// -a, -a, a, a, -a, -a, a, a, -a, -a, a, a, -a, -a, a, a, -a, -a, a, a, -a, -a, a}, { x, -v, -z, t, B, -r, -D, p, -E, -q, C, s,
    /// -A, -u, y, w, -w, -y, u, A, -s, -C, q, E, -p, D, r, -B, -t, z, v, -x}, { l, -j, -n, h, -o, -i, m, k, -k, -m, i, o, -h, n, j,
    /// -l, -l, j, n, -h, o, i, -m, -k, k, m, -i, -o, h, -n, -j, l}, { y, -s, -E, r, -z, -x, t, D, -q, A, w, -u, -C, p, -B, -v, v, B,
    /// -p, C, u, -w, -A, q, -D, -t, x, z, -r, E, s, -y}, { f, -d, g, e, -e, -g, d, -f, -f, d, -g, -e, e, g, -d, f, f, -d, g, e, -e,
    /// -g, d, -f, -f, d, -g, -e, e, g, -d, f}, { z, -p, A, y, -q, B, x, -r, C, w, -s, D, v, -t, E, u, -u, -E, t, -v, -D, s, -w, -C,
    /// r, -x, -B, q, -y, -A, p, -z}, { m, -h, l, n, -i, k, o, -j, j, -o, -k, i, -n, -l, h, -m, -m, h, -l, -n, i, -k, -o, j, -j, o, k,
    /// -i, n, l, -h, m}, { A, -r, v, -E, -w, q, -z, -B, s, -u, D, x, -p, y, C, -t, t, -C, -y, p, -x, -D, u, -s, B, z, -q, w, E, -v,
    /// r, -A}, { c, -b, b, -c, -c, b, -b, c, c, -b, b, -c, -c, b, -b, c, c, -b, b, -c, -c, b, -b, c, c, -b, b, -c, -c, b, -b, c}, {
    /// B, -u, q, -x, E, y, -r, t, -A, -C, v, -p, w, -D, -z, s, -s, z, D, -w, p, -v, C, A, -t, r, -y, -E, x, -q, u, -B}, { n, -k, h,
    /// -j, m, o, -l, i, -i, l, -o, -m, j, -h, k, -n, -n, k, -h, j, -m, -o, l, -i, i, -l, o, m, -j, h, -k, n}, { C, -x, s, -q, v, -A,
    /// -E, z, -u, p, -t, y, -D, -B, w, -r, r, -w, B, D, -y, t, -p, u, -z, E, A, -v, q, -s, x, -C}, { g, -f, e, -d, d, -e, f, -g, -g,
    /// f, -e, d, -d, e, -f, g, g, -f, e, -d, d, -e, f, -g, -g, f, -e, d, -d, e, -f, g}, { D, -A, x, -u, r, -p, s, -v, y, -B, E, C,
    /// -z, w, -t, q, -q, t, -w, z, -C, -E, B, -y, v, -s, p, -r, u, -x, A, -D}, { o, -n, m, -l, k, -j, i, -h, h, -i, j, -k, l, -m, n,
    /// -o, -o, n, -m, l, -k, j, -i, h, -h, i, -j, k, -l, m, -n, o}, { E, -D, C, -B, A, -z, y, -x, w, -v, u, -t, s, -r, q, -p, p, -q,
    /// r, -s, t, -u, v, -w, x, -y, z, -A, B, -C, D, -E}, }
    /// </summary>
    internal static void VvcInvDct2_32(HPtr<int> coeffs, int stride, ulong nz)
    {
        int a = 64, b = 83, c = 36, d = 89, e = 75, f = 50, g = 18, h = 90;
        int i = 87, j = 80, k = 70, l = 57, m = 43, n = 25, o = 9, p = 90;
        int q = 90, r = 88, s = 85, t = 82, u = 78, v = 73, w = 67, x = 61;
        int y = 54, z = 46, a2 = 38, b2 = 31, c2 = 22, d2 = 13, e_ = 4;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];
        int x2 = coeffs[2 * stride], x3 = coeffs[3 * stride];
        int x4 = coeffs[4 * stride], x5 = coeffs[5 * stride];
        int x6 = coeffs[6 * stride], x7 = coeffs[7 * stride];
        int x8 = coeffs[8 * stride], x9 = coeffs[9 * stride];
        int x10 = coeffs[10 * stride], x11 = coeffs[11 * stride];
        int x12 = coeffs[12 * stride], x13 = coeffs[13 * stride];
        int x14 = coeffs[14 * stride], x15 = coeffs[15 * stride];
        int x16 = coeffs[16 * stride], x17 = coeffs[17 * stride];
        int x18 = coeffs[18 * stride], x19 = coeffs[19 * stride];
        int x20 = coeffs[20 * stride], x21 = coeffs[21 * stride];
        int x22 = coeffs[22 * stride], x23 = coeffs[23 * stride];
        int x24 = coeffs[24 * stride], x25 = coeffs[25 * stride];
        int x26 = coeffs[26 * stride], x27 = coeffs[27 * stride];
        int x28 = coeffs[28 * stride], x29 = coeffs[29 * stride];
        int x30 = coeffs[30 * stride], x31 = coeffs[31 * stride];
        Span<int> eeee = [a * (x0 + (nz > 16UL ? x16 : 0)), a * (x0 + (nz > 16UL ? -x16 : 0))];
        Span<int> eeeo = [(nz > 8UL ? b * x8 : 0) + (nz > 16UL ? c * x24 : 0), (nz > 8UL ? c * x8 : 0) + (nz > 16UL ? -b * x24 : 0)];
        Span<int> eee = [eeee[0] + eeeo[0], eeee[1] + eeeo[1], eeee[1] - eeeo[1], eeee[0] - eeeo[0]];
        Span<int> eeo = [(nz > 4UL ? d * x4 : 0) + (nz > 8UL ? e * x12 : 0) + (nz > 16UL ? f * x20 + g * x28 : 0), (nz > 4UL ? e * x4 : 0) + (nz > 8UL ? -g * x12 : 0) + (nz > 16UL ? -d * x20 - f * x28 : 0), (nz > 4UL ? f * x4 : 0) + (nz > 8UL ? -d * x12 : 0) + (nz > 16UL ? g * x20 + e * x28 : 0), (nz > 4UL ? g * x4 : 0) + (nz > 8UL ? -f * x12 : 0) + (nz > 16UL ? e * x20 - d * x28 : 0)];
        Span<int> ee = [eee[0] + eeo[0], eee[1] + eeo[1], eee[2] + eeo[2], eee[3] + eeo[3], eee[3] - eeo[3], eee[2] - eeo[2], eee[1] - eeo[1], eee[0] - eeo[0]];
        Span<int> eo = [(nz > 2UL ? h * x2 : 0) + (nz > 4UL ? i * x6 : 0) + (nz > 8UL ? j * x10 + k * x14 : 0) + (nz > 16UL ? l * x18 + m * x22 + n * x26 + o * x30 : 0), (nz > 2UL ? i * x2 : 0) + (nz > 4UL ? l * x6 : 0) + (nz > 8UL ? o * x10 - m * x14 : 0) + (nz > 16UL ? -j * x18 - h * x22 - k * x26 - n * x30 : 0), (nz > 2UL ? j * x2 : 0) + (nz > 4UL ? o * x6 : 0) + (nz > 8UL ? -k * x10 - i * x14 : 0) + (nz > 16UL ? -n * x18 + l * x22 + h * x26 + m * x30 : 0), (nz > 2UL ? k * x2 : 0) + (nz > 4UL ? -m * x6 : 0) + (nz > 8UL ? -i * x10 + o * x14 : 0) + (nz > 16UL ? h * x18 + n * x22 - j * x26 - l * x30 : 0), (nz > 2UL ? l * x2 : 0) + (nz > 4UL ? -j * x6 : 0) + (nz > 8UL ? -n * x10 + h * x14 : 0) + (nz > 16UL ? -o * x18 - i * x22 + m * x26 + k * x30 : 0), (nz > 2UL ? m * x2 : 0) + (nz > 4UL ? -h * x6 : 0) + (nz > 8UL ? l * x10 + n * x14 : 0) + (nz > 16UL ? -i * x18 + k * x22 + o * x26 - j * x30 : 0), (nz > 2UL ? n * x2 : 0) + (nz > 4UL ? -k * x6 : 0) + (nz > 8UL ? h * x10 - j * x14 : 0) + (nz > 16UL ? m * x18 + o * x22 - l * x26 + i * x30 : 0), (nz > 2UL ? o * x2 : 0) + (nz > 4UL ? -n * x6 : 0) + (nz > 8UL ? m * x10 - l * x14 : 0) + (nz > 16UL ? k * x18 - j * x22 + i * x26 - h * x30 : 0)];
        Span<int> e2 = [ee[0] + eo[0], ee[1] + eo[1], ee[2] + eo[2], ee[3] + eo[3], ee[4] + eo[4], ee[5] + eo[5], ee[6] + eo[6], ee[7] + eo[7], ee[7] - eo[7], ee[6] - eo[6], ee[5] - eo[5], ee[4] - eo[4], ee[3] - eo[3], ee[2] - eo[2], ee[1] - eo[1], ee[0] - eo[0]];
        Span<int> o2 = [p * x1 + (nz > 2UL ? q * x3 : 0) + (nz > 4UL ? r * x5 + s * x7 : 0) + (nz > 8UL ? t * x9 + u * x11 + v * x13 + w * x15 : 0) + (nz > 16UL ? x * x17 + y * x19 + z * x21 + a2 * x23 + b2 * x25 + c2 * x27 + d2 * x29 + e_ * x31 : 0), q * x1 + (nz > 2UL ? t * x3 : 0) + (nz > 4UL ? w * x5 + z * x7 : 0) + (nz > 8UL ? c2 * x9 - e_ * x11 - b2 * x13 - y * x15 : 0) + (nz > 16UL ? -v * x17 - s * x19 - p * x21 - r * x23 - u * x25 - x * x27 - a2 * x29 - d2 * x31 : 0), r * x1 + (nz > 2UL ? w * x3 : 0) + (nz > 4UL ? b2 * x5 - d2 * x7 : 0) + (nz > 8UL ? -y * x9 - t * x11 - p * x13 - u * x15 : 0) + (nz > 16UL ? -z * x17 - e_ * x19 + a2 * x21 + v * x23 + q * x25 + s * x27 + x * x29 + c2 * x31 : 0), s * x1 + (nz > 2UL ? z * x3 : 0) + (nz > 4UL ? -d2 * x5 - w * x7 : 0) + (nz > 8UL ? -p * x9 - v * x11 - c2 * x13 + a2 * x15 : 0) + (nz > 16UL ? t * x17 + r * x19 + y * x21 - e_ * x23 - x * x25 - q * x27 - u * x29 - b2 * x31 : 0), t * x1 + (nz > 2UL ? c2 * x3 : 0) + (nz > 4UL ? -y * x5 - p * x7 : 0) + (nz > 8UL ? -x * x9 + d2 * x11 + u * x13 + s * x15 : 0) + (nz > 16UL ? b2 * x17 - z * x19 - q * x21 - w * x23 + e_ * x25 + v * x27 + r * x29 + a2 * x31 : 0), u * x1 + (nz > 2UL ? -e_ * x3 : 0) + (nz > 4UL ? -t * x5 - v * x7 : 0) + (nz > 8UL ? d2 * x9 + s * x11 + w * x13 - c2 * x15 : 0) + (nz > 16UL ? -r * x17 - x * x19 + b2 * x21 + q * x23 + y * x25 - a2 * x27 - p * x29 - z * x31 : 0), v * x1 + (nz > 2UL ? -b2 * x3 : 0) + (nz > 4UL ? -p * x5 - c2 * x7 : 0) + (nz > 8UL ? u * x9 + w * x11 - a2 * x13 - q * x15 : 0) + (nz > 16UL ? -d2 * x17 + t * x19 + x * x21 - z * x23 - r * x25 - e_ * x27 + s * x29 + y * x31 : 0), w * x1 + (nz > 2UL ? -y * x3 : 0) + (nz > 4UL ? -u * x5 + a2 * x7 : 0) + (nz > 8UL ? s * x9 - c2 * x11 - q * x13 + e_ * x15 : 0) + (nz > 16UL ? p * x17 + d2 * x19 - r * x21 - b2 * x23 + t * x25 + z * x27 - v * x29 - x * x31 : 0), x * x1 + (nz > 2UL ? -v * x3 : 0) + (nz > 4UL ? -z * x5 + t * x7 : 0) + (nz > 8UL ? b2 * x9 - r * x11 - d2 * x13 + p * x15 : 0) + (nz > 16UL ? -e_ * x17 - q * x19 + c2 * x21 + s * x23 - a2 * x25 - u * x27 + y * x29 + w * x31 : 0), y * x1 + (nz > 2UL ? -s * x3 : 0) + (nz > 4UL ? -e_ * x5 + r * x7 : 0) + (nz > 8UL ? -z * x9 - x * x11 + t * x13 + d2 * x15 : 0) + (nz > 16UL ? -q * x17 + a2 * x19 + w * x21 - u * x23 - c2 * x25 + p * x27 - b2 * x29 - v * x31 : 0), z * x1 + (nz > 2UL ? -p * x3 : 0) + (nz > 4UL ? a2 * x5 + y * x7 : 0) + (nz > 8UL ? -q * x9 + b2 * x11 + x * x13 - r * x15 : 0) + (nz > 16UL ? c2 * x17 + w * x19 - s * x21 + d2 * x23 + v * x25 - t * x27 + e_ * x29 + u * x31 : 0), a2 * x1 + (nz > 2UL ? -r * x3 : 0) + (nz > 4UL ? v * x5 - e_ * x7 : 0) + (nz > 8UL ? -w * x9 + q * x11 - z * x13 - b2 * x15 : 0) + (nz > 16UL ? s * x17 - u * x19 + d2 * x21 + x * x23 - p * x25 + y * x27 + c2 * x29 - t * x31 : 0), b2 * x1 + (nz > 2UL ? -u * x3 : 0) + (nz > 4UL ? q * x5 - x * x7 : 0) + (nz > 8UL ? e_ * x9 + y * x11 - r * x13 + t * x15 : 0) + (nz > 16UL ? -a2 * x17 - c2 * x19 + v * x21 - p * x23 + w * x25 - d2 * x27 - z * x29 + s * x31 : 0), c2 * x1 + (nz > 2UL ? -x * x3 : 0) + (nz > 4UL ? s * x5 - q * x7 : 0) + (nz > 8UL ? v * x9 - a2 * x11 - e_ * x13 + z * x15 : 0) + (nz > 16UL ? -u * x17 + p * x19 - t * x21 + y * x23 - d2 * x25 - b2 * x27 + w * x29 - r * x31 : 0), d2 * x1 + (nz > 2UL ? -a2 * x3 : 0) + (nz > 4UL ? x * x5 - u * x7 : 0) + (nz > 8UL ? r * x9 - p * x11 + s * x13 - v * x15 : 0) + (nz > 16UL ? y * x17 - b2 * x19 + e_ * x21 + c2 * x23 - z * x25 + w * x27 - t * x29 + q * x31 : 0), e_ * x1 + (nz > 2UL ? -d2 * x3 : 0) + (nz > 4UL ? c2 * x5 - b2 * x7 : 0) + (nz > 8UL ? a2 * x9 - z * x11 + y * x13 - x * x15 : 0) + (nz > 16UL ? w * x17 - v * x19 + u * x21 - t * x23 + s * x25 - r * x27 + q * x29 - p * x31 : 0)];

        coeffs[0 * stride] = e2[0] + o2[0];
        coeffs[1 * stride] = e2[1] + o2[1];
        coeffs[2 * stride] = e2[2] + o2[2];
        coeffs[3 * stride] = e2[3] + o2[3];
        coeffs[4 * stride] = e2[4] + o2[4];
        coeffs[5 * stride] = e2[5] + o2[5];
        coeffs[6 * stride] = e2[6] + o2[6];
        coeffs[7 * stride] = e2[7] + o2[7];
        coeffs[8 * stride] = e2[8] + o2[8];
        coeffs[9 * stride] = e2[9] + o2[9];
        coeffs[10 * stride] = e2[10] + o2[10];
        coeffs[11 * stride] = e2[11] + o2[11];
        coeffs[12 * stride] = e2[12] + o2[12];
        coeffs[13 * stride] = e2[13] + o2[13];
        coeffs[14 * stride] = e2[14] + o2[14];
        coeffs[15 * stride] = e2[15] + o2[15];
        coeffs[16 * stride] = e2[15] - o2[15];
        coeffs[17 * stride] = e2[14] - o2[14];
        coeffs[18 * stride] = e2[13] - o2[13];
        coeffs[19 * stride] = e2[12] - o2[12];
        coeffs[20 * stride] = e2[11] - o2[11];
        coeffs[21 * stride] = e2[10] - o2[10];
        coeffs[22 * stride] = e2[9] - o2[9];
        coeffs[23 * stride] = e2[8] - o2[8];
        coeffs[24 * stride] = e2[7] - o2[7];
        coeffs[25 * stride] = e2[6] - o2[6];
        coeffs[26 * stride] = e2[5] - o2[5];
        coeffs[27 * stride] = e2[4] - o2[4];
        coeffs[28 * stride] = e2[3] - o2[3];
        coeffs[29 * stride] = e2[2] - o2[2];
        coeffs[30 * stride] = e2[1] - o2[1];
        coeffs[31 * stride] = e2[0] - o2[0];
    }

    internal static void InvDct2_64(HPtr<int> coeffs, int stride, ulong nz, int shift, int clipBits)
    {
        int aa = 64, ab = 83, ac = 36, ad = 89, ae = 75, af = 50, ag = 18, ah = 90;
        int ai = 87, aj = 80, ak = 70, al = 57, am = 43, an = 25, ao = 9, ap = 90;
        int aq = 90, ar = 88, @as = 85, at = 82, au = 78, av = 73, aw = 67, ax = 61;
        int ay = 54, az = 46, ba = 38, bb = 31, bc = 22, bd = 13, be = 4, bf = 91;
        int bg = 90, bh = 90, bi = 90, bj = 88, bk = 87, bl = 86, bm = 84, bn = 83;
        int bo = 81, bp = 79, bq = 77, br = 73, bs = 71, bt = 69, bu = 65, bv = 62;
        int bw = 59, bx = 56, by = 52, bz = 48, ca = 44, cb = 41, cc = 37, cd = 33;
        int ce = 28, cf = 24, cg = 20, ch = 15, ci = 11, cj = 7, ck = 2;
        int x0 = coeffs[0 * stride], x1 = coeffs[1 * stride];
        int x2 = coeffs[2 * stride], x3 = coeffs[3 * stride];
        int x4 = coeffs[4 * stride], x5 = coeffs[5 * stride];
        int x6 = coeffs[6 * stride], x7 = coeffs[7 * stride];
        int x8 = coeffs[8 * stride], x9 = coeffs[9 * stride];
        int x10 = coeffs[10 * stride], x11 = coeffs[11 * stride];
        int x12 = coeffs[12 * stride], x13 = coeffs[13 * stride];
        int x14 = coeffs[14 * stride], x15 = coeffs[15 * stride];
        int x16 = coeffs[16 * stride], x17 = coeffs[17 * stride];
        int x18 = coeffs[18 * stride], x19 = coeffs[19 * stride];
        int x20 = coeffs[20 * stride], x21 = coeffs[21 * stride];
        int x22 = coeffs[22 * stride], x23 = coeffs[23 * stride];
        int x24 = coeffs[24 * stride], x25 = coeffs[25 * stride];
        int x26 = coeffs[26 * stride], x27 = coeffs[27 * stride];
        int x28 = coeffs[28 * stride], x29 = coeffs[29 * stride];
        int x30 = coeffs[30 * stride], x31 = coeffs[31 * stride];
        // according to vvc specification, x31 to x63 are zeros
        Span<int> eeeee = [aa * x0, aa * x0];
        Span<int> eeeeo = [nz > 16UL ? ab * x16 : 0, nz > 16UL ? ac * x16 : 0];
        Span<int> eeee = [eeeee[0] + eeeeo[0], eeeee[1] + eeeeo[1], eeeee[1] - eeeeo[1], eeeee[0] - eeeeo[0]];
        Span<int> eeeo = [(nz > 8UL ? ad * x8 : 0) + (nz > 16UL ? ae * x24 : 0), (nz > 8UL ? ae * x8 : 0) + (nz > 16UL ? -ag * x24 : 0), (nz > 8UL ? af * x8 : 0) + (nz > 16UL ? -ad * x24 : 0), (nz > 8UL ? ag * x8 : 0) + (nz > 16UL ? -af * x24 : 0)];
        Span<int> eee = [eeee[0] + eeeo[0], eeee[1] + eeeo[1], eeee[2] + eeeo[2], eeee[3] + eeeo[3], eeee[3] - eeeo[3], eeee[2] - eeeo[2], eeee[1] - eeeo[1], eeee[0] - eeeo[0]];
        Span<int> eeo = [(nz > 4UL ? ah * x4 : 0) + (nz > 8UL ? ai * x12 : 0) + (nz > 16UL ? aj * x20 + ak * x28 : 0), (nz > 4UL ? ai * x4 : 0) + (nz > 8UL ? al * x12 : 0) + (nz > 16UL ? ao * x20 - am * x28 : 0), (nz > 4UL ? aj * x4 : 0) + (nz > 8UL ? ao * x12 : 0) + (nz > 16UL ? -ak * x20 - ai * x28 : 0), (nz > 4UL ? ak * x4 : 0) + (nz > 8UL ? -am * x12 : 0) + (nz > 16UL ? -ai * x20 + ao * x28 : 0), (nz > 4UL ? al * x4 : 0) + (nz > 8UL ? -aj * x12 : 0) + (nz > 16UL ? -an * x20 + ah * x28 : 0), (nz > 4UL ? am * x4 : 0) + (nz > 8UL ? -ah * x12 : 0) + (nz > 16UL ? al * x20 + an * x28 : 0), (nz > 4UL ? an * x4 : 0) + (nz > 8UL ? -ak * x12 : 0) + (nz > 16UL ? ah * x20 - aj * x28 : 0), (nz > 4UL ? ao * x4 : 0) + (nz > 8UL ? -an * x12 : 0) + (nz > 16UL ? am * x20 - al * x28 : 0)];
        Span<int> ee = [eee[0] + eeo[0], eee[1] + eeo[1], eee[2] + eeo[2], eee[3] + eeo[3], eee[4] + eeo[4], eee[5] + eeo[5], eee[6] + eeo[6], eee[7] + eeo[7], eee[7] - eeo[7], eee[6] - eeo[6], eee[5] - eeo[5], eee[4] - eeo[4], eee[3] - eeo[3], eee[2] - eeo[2], eee[1] - eeo[1], eee[0] - eeo[0]];
        Span<int> eo = [(nz > 2UL ? ap * x2 : 0) + (nz > 4UL ? aq * x6 : 0) + (nz > 8UL ? ar * x10 + @as * x14 : 0) + (nz > 16UL ? at * x18 + au * x22 + av * x26 + aw * x30 : 0), (nz > 2UL ? aq * x2 : 0) + (nz > 4UL ? at * x6 : 0) + (nz > 8UL ? aw * x10 + az * x14 : 0) + (nz > 16UL ? bc * x18 - be * x22 - bb * x26 - ay * x30 : 0), (nz > 2UL ? ar * x2 : 0) + (nz > 4UL ? aw * x6 : 0) + (nz > 8UL ? bb * x10 - bd * x14 : 0) + (nz > 16UL ? -ay * x18 - at * x22 - ap * x26 - au * x30 : 0), (nz > 2UL ? @as * x2 : 0) + (nz > 4UL ? az * x6 : 0) + (nz > 8UL ? -bd * x10 - aw * x14 : 0) + (nz > 16UL ? -ap * x18 - av * x22 - bc * x26 + ba * x30 : 0), (nz > 2UL ? at * x2 : 0) + (nz > 4UL ? bc * x6 : 0) + (nz > 8UL ? -ay * x10 - ap * x14 : 0) + (nz > 16UL ? -ax * x18 + bd * x22 + au * x26 + @as * x30 : 0), (nz > 2UL ? au * x2 : 0) + (nz > 4UL ? -be * x6 : 0) + (nz > 8UL ? -at * x10 - av * x14 : 0) + (nz > 16UL ? bd * x18 + @as * x22 + aw * x26 - bc * x30 : 0), (nz > 2UL ? av * x2 : 0) + (nz > 4UL ? -bb * x6 : 0) + (nz > 8UL ? -ap * x10 - bc * x14 : 0) + (nz > 16UL ? au * x18 + aw * x22 - ba * x26 - aq * x30 : 0), (nz > 2UL ? aw * x2 : 0) + (nz > 4UL ? -ay * x6 : 0) + (nz > 8UL ? -au * x10 + ba * x14 : 0) + (nz > 16UL ? @as * x18 - bc * x22 - aq * x26 + be * x30 : 0), (nz > 2UL ? ax * x2 : 0) + (nz > 4UL ? -av * x6 : 0) + (nz > 8UL ? -az * x10 + at * x14 : 0) + (nz > 16UL ? bb * x18 - ar * x22 - bd * x26 + ap * x30 : 0), (nz > 2UL ? ay * x2 : 0) + (nz > 4UL ? -@as * x6 : 0) + (nz > 8UL ? -be * x10 + ar * x14 : 0) + (nz > 16UL ? -az * x18 - ax * x22 + at * x26 + bd * x30 : 0), (nz > 2UL ? az * x2 : 0) + (nz > 4UL ? -ap * x6 : 0) + (nz > 8UL ? ba * x10 + ay * x14 : 0) + (nz > 16UL ? -aq * x18 + bb * x22 + ax * x26 - ar * x30 : 0), (nz > 2UL ? ba * x2 : 0) + (nz > 4UL ? -ar * x6 : 0) + (nz > 8UL ? av * x10 - be * x14 : 0) + (nz > 16UL ? -aw * x18 + aq * x22 - az * x26 - bb * x30 : 0), (nz > 2UL ? bb * x2 : 0) + (nz > 4UL ? -au * x6 : 0) + (nz > 8UL ? aq * x10 - ax * x14 : 0) + (nz > 16UL ? be * x18 + ay * x22 - ar * x26 + at * x30 : 0), (nz > 2UL ? bc * x2 : 0) + (nz > 4UL ? -ax * x6 : 0) + (nz > 8UL ? @as * x10 - aq * x14 : 0) + (nz > 16UL ? av * x18 - ba * x22 - be * x26 + az * x30 : 0), (nz > 2UL ? bd * x2 : 0) + (nz > 4UL ? -ba * x6 : 0) + (nz > 8UL ? ax * x10 - au * x14 : 0) + (nz > 16UL ? ar * x18 - ap * x22 + @as * x26 - av * x30 : 0), (nz > 2UL ? be * x2 : 0) + (nz > 4UL ? -bd * x6 : 0) + (nz > 8UL ? bc * x10 - bb * x14 : 0) + (nz > 16UL ? ba * x18 - az * x22 + ay * x26 - ax * x30 : 0)];
        Span<int> e = [ee[0] + eo[0], ee[1] + eo[1], ee[2] + eo[2], ee[3] + eo[3], ee[4] + eo[4], ee[5] + eo[5], ee[6] + eo[6], ee[7] + eo[7], ee[8] + eo[8], ee[9] + eo[9], ee[10] + eo[10], ee[11] + eo[11], ee[12] + eo[12], ee[13] + eo[13], ee[14] + eo[14], ee[15] + eo[15], ee[15] - eo[15], ee[14] - eo[14], ee[13] - eo[13], ee[12] - eo[12], ee[11] - eo[11], ee[10] - eo[10], ee[9] - eo[9], ee[8] - eo[8], ee[7] - eo[7], ee[6] - eo[6], ee[5] - eo[5], ee[4] - eo[4], ee[3] - eo[3], ee[2] - eo[2], ee[1] - eo[1], ee[0] - eo[0]];
        Span<int> o = [bf * x1 + (nz > 2UL ? bg * x3 : 0) + (nz > 4UL ? bh * x5 + bi * x7 : 0) + (nz > 8UL ? bj * x9 + bk * x11 + bl * x13 + bm * x15 : 0) + (nz > 16UL ? bn * x17 + bo * x19 + bp * x21 + bq * x23 + br * x25 + bs * x27 + bt * x29 + bu * x31 : 0), bg * x1 + (nz > 2UL ? bj * x3 : 0) + (nz > 4UL ? bm * x5 + bp * x7 : 0) + (nz > 8UL ? bs * x9 + bv * x11 + by * x13 + cb * x15 : 0) + (nz > 16UL ? ce * x17 + ch * x19 + ck * x21 - ci * x23 + -cf * x25 - cc * x27 - bz * x29 - bw * x31 : 0), bh * x1 + (nz > 2UL ? bm * x3 : 0) + (nz > 4UL ? br * x5 + bw * x7 : 0) + (nz > 8UL ? cb * x9 + cg * x11 - ck * x13 - cf * x15 : 0) + (nz > 16UL ? -ca * x17 - bv * x19 - bq * x21 - bl * x23 + -bg * x25 - bi * x27 - bn * x29 - bs * x31 : 0), bi * x1 + (nz > 2UL ? bp * x3 : 0) + (nz > 4UL ? bw * x5 + cd * x7 : 0) + (nz > 8UL ? ck * x9 - ce * x11 - bx * x13 - bq * x15 : 0) + (nz > 16UL ? -bj * x17 - bh * x19 - bo * x21 - bv * x23 + -cc * x25 - cj * x27 + cf * x29 + by * x31 : 0), bj * x1 + (nz > 2UL ? bs * x3 : 0) + (nz > 4UL ? cb * x5 + ck * x7 : 0) + (nz > 8UL ? -cc * x9 - bt * x11 - bk * x13 - bi * x15 : 0) + (nz > 16UL ? -br * x17 - ca * x19 - cj * x21 + cd * x23 + bu * x25 + bl * x27 + bh * x29 + bq * x31 : 0), bk * x1 + (nz > 2UL ? bv * x3 : 0) + (nz > 4UL ? cg * x5 - ce * x7 : 0) + (nz > 8UL ? -bt * x9 - bi * x11 - bm * x13 - bx * x15 : 0) + (nz > 16UL ? -ci * x17 + cc * x19 + br * x21 + bg * x23 + bo * x25 + bz * x27 + ck * x29 - ca * x31 : 0), bl * x1 + (nz > 2UL ? by * x3 : 0) + (nz > 4UL ? -ck * x5 - bx * x7 : 0) + (nz > 8UL ? -bk * x9 - bm * x11 - bz * x13 + cj * x15 : 0) + (nz > 16UL ? bw * x17 + bj * x19 + bn * x21 + ca * x23 + -ci * x25 - bv * x27 - bi * x29 - bo * x31 : 0), bm * x1 + (nz > 2UL ? cb * x3 : 0) + (nz > 4UL ? -cf * x5 - bq * x7 : 0) + (nz > 8UL ? -bi * x9 - bx * x11 + cj * x13 + bu * x15 : 0) + (nz > 16UL ? bf * x17 + bt * x19 + ci * x21 - by * x23 + -bj * x25 - bp * x27 - ce * x29 + cc * x31 : 0), bn * x1 + (nz > 2UL ? ce * x3 : 0) + (nz > 4UL ? -ca * x5 - bj * x7 : 0) + (nz > 8UL ? -br * x9 - ci * x11 + bw * x13 + bf * x15 : 0) + (nz > 16UL ? bv * x17 - cj * x19 - bs * x21 - bi * x23 + -bz * x25 + cf * x27 + bo * x29 + bm * x31 : 0), bo * x1 + (nz > 2UL ? ch * x3 : 0) + (nz > 4UL ? -bv * x5 - bh * x7 : 0) + (nz > 8UL ? -ca * x9 + cc * x11 + bj * x13 + bt * x15 : 0) + (nz > 16UL ? -cj * x17 - bq * x19 - bm * x21 - cf * x23 + bx * x25 + bf * x27 + by * x29 - ce * x31 : 0), bp * x1 + (nz > 2UL ? ck * x3 : 0) + (nz > 4UL ? -bq * x5 - bo * x7 : 0) + (nz > 8UL ? -cj * x9 + br * x11 + bn * x13 + ci * x15 : 0) + (nz > 16UL ? -bs * x17 - bm * x19 - ch * x21 + bt * x23 + bl * x25 + cg * x27 - bu * x29 - bk * x31 : 0), bq * x1 + (nz > 2UL ? -ci * x3 : 0) + (nz > 4UL ? -bl * x5 - bv * x7 : 0) + (nz > 8UL ? cd * x9 + bg * x11 + ca * x13 - by * x15 : 0) + (nz > 16UL ? -bi * x17 - cf * x19 + bt * x21 + bn * x23 + ck * x25 - bo * x27 - bs * x29 + cg * x31 : 0), br * x1 + (nz > 2UL ? -cf * x3 : 0) + (nz > 4UL ? -bg * x5 - cc * x7 : 0) + (nz > 8UL ? bu * x9 + bo * x11 - ci * x13 - bj * x15 : 0) + (nz > 16UL ? -bz * x17 + bx * x19 + bl * x21 + ck * x23 + -bm * x25 - bw * x27 + ca * x29 + bi * x31 : 0), bs * x1 + (nz > 2UL ? -cc * x3 : 0) + (nz > 4UL ? -bi * x5 - cj * x7 : 0) + (nz > 8UL ? bl * x9 + bz * x11 - bv * x13 - bp * x15 : 0) + (nz > 16UL ? cf * x17 + bf * x19 + cg * x21 - bo * x23 + -bw * x25 + by * x27 + bm * x29 - ci * x31 : 0), bt * x1 + (nz > 2UL ? -bz * x3 : 0) + (nz > 4UL ? -bn * x5 + cf * x7 : 0) + (nz > 8UL ? bh * x9 + ck * x11 - bi * x13 - ce * x15 : 0) + (nz > 16UL ? bo * x17 + by * x19 - bu * x21 - bs * x23 + ca * x25 + bm * x27 - cg * x29 - bg * x31 : 0), bu * x1 + (nz > 2UL ? -bw * x3 : 0) + (nz > 4UL ? -bs * x5 + by * x7 : 0) + (nz > 8UL ? bq * x9 - ca * x11 - bo * x13 + cc * x15 : 0) + (nz > 16UL ? bm * x17 - ce * x19 - bk * x21 + cg * x23 + bi * x25 - ci * x27 - bg * x29 + ck * x31 : 0), bv * x1 + (nz > 2UL ? -bt * x3 : 0) + (nz > 4UL ? -bx * x5 + br * x7 : 0) + (nz > 8UL ? bz * x9 - bp * x11 - cb * x13 + bn * x15 : 0) + (nz > 16UL ? cd * x17 - bl * x19 - cf * x21 + bj * x23 + ch * x25 - bh * x27 - cj * x29 + bf * x31 : 0), bw * x1 + (nz > 2UL ? -bq * x3 : 0) + (nz > 4UL ? -cc * x5 + bk * x7 : 0) + (nz > 8UL ? ci * x9 - bf * x11 + ch * x13 + bl * x15 : 0) + (nz > 16UL ? -cb * x17 - br * x19 + bv * x21 + bx * x23 + -bp * x25 - cd * x27 + bj * x29 + cj * x31 : 0), bx * x1 + (nz > 2UL ? -bn * x3 : 0) + (nz > 4UL ? -ch * x5 + bg * x7 : 0) + (nz > 8UL ? -ce * x9 - bq * x11 + bu * x13 + ca * x15 : 0) + (nz > 16UL ? -bk * x17 - ck * x19 + bj * x21 - cb * x23 + -bt * x25 + br * x27 + cd * x29 - bh * x31 : 0), by * x1 + (nz > 2UL ? -bk * x3 : 0) + (nz > 4UL ? cj * x5 + bn * x7 : 0) + (nz > 8UL ? -bv * x9 - cb * x11 + bh * x13 - cg * x15 : 0) + (nz > 16UL ? -bq * x17 + bs * x19 + ce * x21 - bf * x23 + cd * x25 + bt * x27 - bp * x29 - ch * x31 : 0), bz * x1 + (nz > 2UL ? -bh * x3 : 0) + (nz > 4UL ? ce * x5 + bu * x7 : 0) + (nz > 8UL ? -bm * x9 + cj * x11 + bp * x13 - br * x15 : 0) + (nz > 16UL ? -ch * x17 + bk * x19 - bw * x21 - cc * x23 + bf * x25 - cb * x27 - bx * x29 + bj * x31 : 0), ca * x1 + (nz > 2UL ? -bf * x3 : 0) + (nz > 4UL ? bz * x5 + cb * x7 : 0) + (nz > 8UL ? -bg * x9 + by * x11 + cc * x13 - bh * x15 : 0) + (nz > 16UL ? bx * x17 + cd * x19 - bi * x21 + bw * x23 + ce * x25 - bj * x27 + bv * x29 + cf * x31 : 0), cb * x1 + (nz > 2UL ? -bi * x3 : 0) + (nz > 4UL ? bu * x5 + ci * x7 : 0) + (nz > 8UL ? -bp * x9 + bn * x11 - cg * x13 - bw * x15 : 0) + (nz > 16UL ? bg * x17 - bz * x19 - cd * x21 + bk * x23 + -bs * x25 - ck * x27 + br * x29 - bl * x31 : 0), cc * x1 + (nz > 2UL ? -bl * x3 : 0) + (nz > 4UL ? bp * x5 - cg * x7 : 0) + (nz > 8UL ? -by * x9 + bh * x11 - bt * x13 + ck * x15 : 0) + (nz > 16UL ? bu * x17 - bg * x19 + bx * x21 + ch * x23 + -bq * x25 + bk * x27 - cb * x29 - cd * x31 : 0), cd * x1 + (nz > 2UL ? -bo * x3 : 0) + (nz > 4UL ? bk * x5 - bz * x7 : 0) + (nz > 8UL ? -ch * x9 + bs * x11 - bg * x13 + bv * x15 : 0) + (nz > 16UL ? -ck * x17 - bw * x19 + bh * x21 - br * x23 + cg * x25 + ca * x27 - bl * x29 + bn * x31 : 0), ce * x1 + (nz > 2UL ? -br * x3 : 0) + (nz > 4UL ? bf * x5 - bs * x7 : 0) + (nz > 8UL ? cf * x9 + cd * x11 - bq * x13 + bg * x15 : 0) + (nz > 16UL ? -bt * x17 + cg * x19 + cc * x21 - bp * x23 + bh * x25 - bu * x27 + ch * x29 + cb * x31 : 0), cf * x1 + (nz > 2UL ? -bu * x3 : 0) + (nz > 4UL ? bj * x5 - bl * x7 : 0) + (nz > 8UL ? bw * x9 - ch * x11 - cd * x13 + bs * x15 : 0) + (nz > 16UL ? -bh * x17 + bn * x19 - by * x21 + cj * x23 + cb * x25 - bq * x27 + bf * x29 - bp * x31 : 0), cg * x1 + (nz > 2UL ? -bx * x3 : 0) + (nz > 4UL ? bo * x5 - bf * x7 : 0) + (nz > 8UL ? bn * x9 - bw * x11 + cf * x13 + ch * x15 : 0) + (nz > 16UL ? -by * x17 + bp * x19 - bg * x21 + bm * x23 + -bv * x25 + ce * x27 + ci * x29 - bz * x31 : 0), ch * x1 + (nz > 2UL ? -ca * x3 : 0) + (nz > 4UL ? bt * x5 - bm * x7 : 0) + (nz > 8UL ? bf * x9 - bl * x11 + bs * x13 - bz * x15 : 0) + (nz > 16UL ? cg * x17 + ci * x19 - cb * x21 + bu * x23 + -bn * x25 + bg * x27 - bk * x29 + br * x31 : 0), ci * x1 + (nz > 2UL ? -cd * x3 : 0) + (nz > 4UL ? by * x5 - bt * x7 : 0) + (nz > 8UL ? bo * x9 - bj * x11 + bf * x13 - bk * x15 : 0) + (nz > 16UL ? bp * x17 - bu * x19 + bz * x21 - ce * x23 + cj * x25 + ch * x27 - cc * x29 + bx * x31 : 0), cj * x1 + (nz > 2UL ? -cg * x3 : 0) + (nz > 4UL ? cd * x5 - ca * x7 : 0) + (nz > 8UL ? bx * x9 - bu * x11 + br * x13 - bo * x15 : 0) + (nz > 16UL ? bl * x17 - bi * x19 + bf * x21 - bh * x23 + bk * x25 - bn * x27 + bq * x29 - bt * x31 : 0), ck * x1 + (nz > 2UL ? -cj * x3 : 0) + (nz > 4UL ? ci * x5 - ch * x7 : 0) + (nz > 8UL ? cg * x9 - cf * x11 + ce * x13 - cd * x15 : 0) + (nz > 16UL ? cc * x17 - cb * x19 + ca * x21 - bz * x23 + by * x25 - bx * x27 + bw * x29 - bv * x31 : 0)];

        if (shift != 0)
        {
            int add = 1 << shift - 1;

            for (int i = 0; i < 32; i++)
            {
                int a = (int)((long)e[i] + (long)o[i] + (long)add >> shift);
                int b = (int)((long)e[i] - (long)o[i] + (long)add >> shift);

                coeffs[i * stride] = clipBits != 0 ? ClipIntP2(a, clipBits) : a;
                coeffs[(63 - i) * stride] = clipBits != 0 ? ClipIntP2(b, clipBits) : b;
            }
            return;
        }

        coeffs[0 * stride] = e[0] + o[0];
        coeffs[1 * stride] = e[1] + o[1];
        coeffs[2 * stride] = e[2] + o[2];
        coeffs[3 * stride] = e[3] + o[3];
        coeffs[4 * stride] = e[4] + o[4];
        coeffs[5 * stride] = e[5] + o[5];
        coeffs[6 * stride] = e[6] + o[6];
        coeffs[7 * stride] = e[7] + o[7];
        coeffs[8 * stride] = e[8] + o[8];
        coeffs[9 * stride] = e[9] + o[9];
        coeffs[10 * stride] = e[10] + o[10];
        coeffs[11 * stride] = e[11] + o[11];
        coeffs[12 * stride] = e[12] + o[12];
        coeffs[13 * stride] = e[13] + o[13];
        coeffs[14 * stride] = e[14] + o[14];
        coeffs[15 * stride] = e[15] + o[15];
        coeffs[16 * stride] = e[16] + o[16];
        coeffs[17 * stride] = e[17] + o[17];
        coeffs[18 * stride] = e[18] + o[18];
        coeffs[19 * stride] = e[19] + o[19];
        coeffs[20 * stride] = e[20] + o[20];
        coeffs[21 * stride] = e[21] + o[21];
        coeffs[22 * stride] = e[22] + o[22];
        coeffs[23 * stride] = e[23] + o[23];
        coeffs[24 * stride] = e[24] + o[24];
        coeffs[25 * stride] = e[25] + o[25];
        coeffs[26 * stride] = e[26] + o[26];
        coeffs[27 * stride] = e[27] + o[27];
        coeffs[28 * stride] = e[28] + o[28];
        coeffs[29 * stride] = e[29] + o[29];
        coeffs[30 * stride] = e[30] + o[30];
        coeffs[31 * stride] = e[31] + o[31];
        coeffs[32 * stride] = e[31] - o[31];
        coeffs[33 * stride] = e[30] - o[30];
        coeffs[34 * stride] = e[29] - o[29];
        coeffs[35 * stride] = e[28] - o[28];
        coeffs[36 * stride] = e[27] - o[27];
        coeffs[37 * stride] = e[26] - o[26];
        coeffs[38 * stride] = e[25] - o[25];
        coeffs[39 * stride] = e[24] - o[24];
        coeffs[40 * stride] = e[23] - o[23];
        coeffs[41 * stride] = e[22] - o[22];
        coeffs[42 * stride] = e[21] - o[21];
        coeffs[43 * stride] = e[20] - o[20];
        coeffs[44 * stride] = e[19] - o[19];
        coeffs[45 * stride] = e[18] - o[18];
        coeffs[46 * stride] = e[17] - o[17];
        coeffs[47 * stride] = e[16] - o[16];
        coeffs[48 * stride] = e[15] - o[15];
        coeffs[49 * stride] = e[14] - o[14];
        coeffs[50 * stride] = e[13] - o[13];
        coeffs[51 * stride] = e[12] - o[12];
        coeffs[52 * stride] = e[11] - o[11];
        coeffs[53 * stride] = e[10] - o[10];
        coeffs[54 * stride] = e[9] - o[9];
        coeffs[55 * stride] = e[8] - o[8];
        coeffs[56 * stride] = e[7] - o[7];
        coeffs[57 * stride] = e[6] - o[6];
        coeffs[58 * stride] = e[5] - o[5];
        coeffs[59 * stride] = e[4] - o[4];
        coeffs[60 * stride] = e[3] - o[3];
        coeffs[61 * stride] = e[2] - o[2];
        coeffs[62 * stride] = e[1] - o[1];
        coeffs[63 * stride] = e[0] - o[0];
    }

    internal static void VvcInvDct2_64(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDct2_64(coeffs, stride, nz, 0, 0);
    }

    internal static void VvcInvDct2_64Scaled(HPtr<int> coeffs, int stride, ulong nz, int shift, int clipBits)
    {
        InvDct2_64(coeffs, stride, nz, shift, clipBits);
    }

    internal static void MatrixMul(HPtr<int> coeffs, int stride, HPtr<sbyte> matrix, int size, ulong nz)
    {
        // for dst7 and dct8, coeffs > 16 are zero out
        InlineArray16<int> tmpBuf = default;
        Span<int> tmp = tmpBuf;

        for (int i = 0; (ulong)i < nz; i++)
            tmp[i] = coeffs[i * stride];

        for (int i = 0; i < size; i++)
        {
            int o = 0;

            for (int j = 0; (ulong)j < nz; j++)
                o += tmp[j] * matrix[j * size];
            coeffs[0] = o;
            coeffs += stride;
            matrix++;
        }
    }

    internal static void InvDct8(HPtr<int> coeffs, int stride, HPtr<sbyte> matrix, int size, ulong nz)
    {
        MatrixMul(coeffs, stride, matrix, size, nz);
    }

    internal static void VvcInvDct8_4(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDct8(coeffs, stride, VvcDct8_4x4.H(), 4, nz);
    }

    internal static void VvcInvDct8_8(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDct8(coeffs, stride, VvcDct8_8x8.H(), 8, nz);
    }

    internal static void VvcInvDct8_16(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDct8(coeffs, stride, VvcDct8_16x16.H(), 16, nz);
    }

    internal static void VvcInvDct8_32(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDct8(coeffs, stride, VvcDct8_32x32.H(), 32, nz);
    }

    internal static void InvDst7(HPtr<int> coeffs, int stride, HPtr<sbyte> matrix, int size, ulong nz)
    {
        MatrixMul(coeffs, stride, matrix, size, nz);
    }

    internal static void VvcInvDst7_4(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDst7(coeffs, stride, VvcDst7_4x4.H(), 4, nz);
    }

    internal static void VvcInvDst7_8(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDst7(coeffs, stride, VvcDst7_8x8.H(), 8, nz);
    }

    internal static void VvcInvDst7_16(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDst7(coeffs, stride, VvcDst7_16x16.H(), 16, nz);
    }

    internal static void VvcInvDst7_32(HPtr<int> coeffs, int stride, ulong nz)
    {
        InvDst7(coeffs, stride, VvcDst7_32x32.H(), 32, nz);
    }

    internal static void VvcInvLfnst1d(Ptr<int> v, Ptr<int> u, int noZeroSize, int nTrS, int predModeIntra, int lfnstIdx, int log2TransformRange)
    {
        int lfnstTrSetIdx = predModeIntra < 0 ? 1 : VvcLfnstTrSetIndex[predModeIntra];
        HPtr<sbyte> trMat = (nTrS > 16 ? VvcLfnst8x8.H(lfnstTrSetIdx * 1536 + (lfnstIdx - 1) * 768) : VvcLfnst4x4.H(lfnstTrSetIdx * 512 + (lfnstIdx - 1) * 256));

        for (int j = 0; j < nTrS; j++, trMat++)
        {
            int t = 0;

            for (int i = 0; i < noZeroSize; i++)
                t += u[i] * trMat[i * nTrS];
            v[j] = ClipIntP2(t + 64 >> 7, log2TransformRange);
        }
    }
}
