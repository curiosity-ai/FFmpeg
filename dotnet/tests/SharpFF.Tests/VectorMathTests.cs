using SharpFF.Util;

namespace SharpFF.Tests;

public sealed class VectorMathTests
{
    /// <summary>The vector sine has the bits of the C library's sinf, which MathF.Sin calls, also for NaN, infinities and large values.</summary>
    [Fact]
    public void SineHasTheBitsOfTheLibrary()
    {
        var v = new float[100_003];
        var random = new Random(1);
        for (int i = 0; i < v.Length; i++)
            v[i] = i % 3 == 0 ? (float)(random.NextDouble() * 8 - 4) : i % 3 == 1 ? (float)(random.NextDouble() * 300 - 150) : BitConverter.Int32BitsToSingle(random.Next(int.MinValue, int.MaxValue));
        (v[0], v[1], v[2], v[3], v[4]) = (0f, -0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity);
        var expected = Array.ConvertAll(v, MathF.Sin);
        VectorMath.Sin(v);
        for (int i = 0; i < v.Length; i++)
            if (!float.IsNaN(expected[i]) || !float.IsNaN(v[i])) Assert.Equal(BitConverter.SingleToInt32Bits(expected[i]), BitConverter.SingleToInt32Bits(v[i]));
    }
}
