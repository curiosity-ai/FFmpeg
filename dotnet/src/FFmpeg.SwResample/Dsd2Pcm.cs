// Port of libswresample/dsd2pcm.c (LGPL-2.1-or-later).
namespace FFmpeg.SwResample;

/// <summary>DSDContext: 1-bit DSD to float PCM at 1/8 of the bit rate, 96 tap low pass filter.</summary>
internal sealed class Dsd2Pcm
{
    private const int Tables = 6, FifoSize = 16, FifoMask = FifoSize - 1;
    private static readonly double[] s_htaps =
    [
        0.09950731974056658, 0.09562845727714668, 0.08819647126516944, 0.07782552527068175,
        0.06534876523171299, 0.05172629311427257, 0.0379429484910187, 0.02490921351762261,
        0.0133774746265897, 0.003883043418804416, -0.003284703416210726, -0.008080250212687497,
        -0.01067241812471033, -0.01139427235000863, -0.0106813877974587, -0.009007905078766049,
        -0.006828859761015335, -0.004535184322001496, -0.002425035959059578, -0.0006922187080790708,
        0.0005700762133516592, 0.001353838005269448, 0.001713709169690937, 0.001742046839472948,
        0.001545601648013235, 0.001226696225277855, 0.0008704322683580222, 0.0005381636200535649,
        0.000266446345425276, 7.002968738383528e-05, -5.279407053811266e-05, -0.0001140625650874684,
        -0.0001304796361231895, -0.0001189970287491285, -9.396247155265073e-05, -6.577634378272832e-05,
        -4.07492895872535e-05, -2.17407957554587e-05, -9.163058931391722e-06, -2.017460145032201e-06,
        1.249721855219005e-06, 2.166655190537392e-06, 1.930520892991082e-06, 1.319400334374195e-06,
        7.410039764949091e-07, 3.423230509967409e-07, 1.244182214744588e-07, 3.130441005359396e-08,
    ];
    private static readonly double[][] s_tables = BuildTables();
    private static readonly byte[] s_reverse = [.. Enumerable.Range(0, 256).Select(static v => { int r = 0; for (int i = 0; i < 8; i++) r |= (v >> i & 1) << (7 - i); return (byte)r; })];

    private readonly byte[] _buf = new byte[FifoSize];
    private int _pos;

    public Dsd2Pcm() => Array.Fill(_buf, (byte)0x69);

    private static double[][] BuildTables()
    {
        var t = new double[Tables][];
        for (int k = 0; k < Tables; k++) t[k] = new double[256];
        for (int e = 0; e < 256; e++)
            for (int k = 0; k < Tables; k++)
            {
                double acc = 0;
                for (int m = 0; m < 8; m++) acc += ((e >> (7 - m) & 1) * 2 - 1) * s_htaps[k * 8 + m];
                t[Tables - 1 - k][e] = acc;
            }
        return t;
    }

    public void Translate(ReadOnlySpan<byte> src, int stride, Span<float> dst)
    {
        int pos = _pos, o = 0;
        var buf = _buf;
        for (int n = 0; n < dst.Length; n++)
        {
            buf[pos] = src[o];
            o += stride;
            int r = (pos - Tables) & FifoMask;
            buf[r] = s_reverse[buf[r]];
            double sum = 0;
            for (int i = 0; i < Tables; i++)
                sum += s_tables[i][buf[(pos - i) & FifoMask]] + s_tables[i][buf[(pos - (Tables * 2 - 1) + i) & FifoMask]];
            dst[n] = (float)sum;
            pos = (pos + 1) & FifoMask;
        }
        _pos = pos;
    }
}
