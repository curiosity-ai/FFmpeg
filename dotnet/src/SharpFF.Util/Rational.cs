// Port of libavutil/rational.{c,h} (LGPL-2.1-or-later).
namespace SharpFF.Util;

public readonly record struct Rational(int Num, int Den) : IComparable<Rational>
{
    public static readonly Rational TimeBaseQ = new(1, FFConst.TimeBase);
    public static readonly Rational Zero = new(0, 1);

    public double ToDouble() => Num / (double)Den;
    public Rational Invert() => new(Den, Num);
    public bool IsValidTimeBase => Num > 0 && Den > 0;

    /// <summary>av_reduce: best approximation of num/den with both terms at most <paramref name="max"/>.</summary>
    public static bool Reduce(out Rational result, long num, long den, long max)
    {
        long a0n = 0, a0d = 1, a1n = 1, a1d = 0;
        bool sign = (num < 0) ^ (den < 0);
        long gcd = MathUtil.Gcd(Math.Abs(num), Math.Abs(den));
        if (gcd != 0)
        {
            num = Math.Abs(num) / gcd;
            den = Math.Abs(den) / gcd;
        }
        if (num <= max && den <= max)
        {
            (a1n, a1d) = (num, den);
            den = 0;
        }
        while (den != 0)
        {
            ulong x = (ulong)(num / den);
            long nextDen = num - den * (long)x;
            long a2n = (long)x * a1n + a0n;
            long a2d = (long)x * a1d + a0d;
            if (a2n > max || a2d > max)
            {
                if (a1n != 0) x = (ulong)((max - a0n) / a1n);
                if (a1d != 0) x = Math.Min(x, (ulong)((max - a0d) / a1d));
                if ((Int128)den * (2 * (Int128)(long)x * a1d + a0d) > (Int128)num * a1d)
                    (a1n, a1d) = ((long)x * a1n + a0n, (long)x * a1d + a0d);
                break;
            }
            (a0n, a0d, a1n, a1d) = (a1n, a1d, a2n, a2d);
            num = den;
            den = nextDen;
        }
        result = new((int)(sign ? -a1n : a1n), (int)a1d);
        return den == 0;
    }

    public static Rational Reduce(long num, long den, long max = int.MaxValue)
    {
        Reduce(out var r, num, den, max);
        return r;
    }

    public static Rational operator *(Rational b, Rational c) => Reduce(b.Num * (long)c.Num, b.Den * (long)c.Den);
    public static Rational operator /(Rational b, Rational c) => b * c.Invert();
    public static Rational operator +(Rational b, Rational c) =>
        Reduce(b.Num * (long)c.Den + c.Num * (long)b.Den, b.Den * (long)c.Den);
    public static Rational operator -(Rational b, Rational c) => b + new Rational(-c.Num, c.Den);

    /// <summary>av_cmp_q; returns int.MinValue for 0/0.</summary>
    public static int Compare(Rational a, Rational b)
    {
        long tmp = a.Num * (long)b.Den - b.Num * (long)a.Den;
        if (tmp != 0) return (int)((tmp ^ a.Den ^ b.Den) >> 63) | 1;
        if (b.Den != 0 && a.Den != 0) return 0;
        if (a.Num != 0 && b.Num != 0) return (a.Num >> 31) - (b.Num >> 31);
        return int.MinValue;
    }

    public int CompareTo(Rational other) => Compare(this, other);

    /// <summary>av_d2q.</summary>
    public static Rational FromDouble(double d, int max)
    {
        if (double.IsNaN(d)) return new(0, 0);
        if (Math.Abs(d) > int.MaxValue + 3L) return new(d < 0 ? -1 : 1, 0);
        int exponent = d == 0 ? 0 : Math.Max(Math.ILogB(d), 0);
        long den = 1L << (62 - exponent);
        Reduce(out var a, (long)Math.Floor(d * den + 0.5), den, max);
        if ((a.Num == 0 || a.Den == 0) && d != 0 && max > 0 && max < int.MaxValue)
            Reduce(out a, (long)Math.Floor(d * den + 0.5), den, int.MaxValue);
        return a;
    }

    /// <summary>av_nearer_q: 1 if q1 is nearer to q, -1 if q2 is, 0 if equal distance.</summary>
    public static int Nearer(Rational q, Rational q1, Rational q2)
    {
        long a = q1.Num * (long)q2.Den + q2.Num * (long)q1.Den;
        long b = 2 * (long)q1.Den * q2.Den;
        long xUp = MathUtil.RescaleRnd(a, q.Den, b, Rounding.Up);
        long xDown = MathUtil.RescaleRnd(a, q.Den, b, Rounding.Down);
        return ((xUp > q.Num ? 1 : 0) - (xDown < q.Num ? 1 : 0)) * Compare(q2, q1);
    }

    public override string ToString() => $"{Num}/{Den}";
}
