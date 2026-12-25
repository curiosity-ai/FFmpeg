namespace FFmpeg.Codec.LibVpx;
internal static class VTrace
{
    private static readonly StreamWriter? s_w = Environment.GetEnvironmentVariable("VPXTRACE") is { } p ? new StreamWriter(p) { AutoFlush = true } : null;
    public static bool On => s_w != null;
    public static void W(string s) => s_w?.WriteLine(s);
    public static uint Sum(ReadOnlySpan<byte> p, int off, int stride, int w, int h, bool high = false) { uint s = 1; if (high) { for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { int i = 2 * (off + y * stride + x); s = s * 31 + p[i] + 256u * p[i + 1]; } return s; } for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) s = s * 31 + p[off + y * stride + x]; return s; }
}
