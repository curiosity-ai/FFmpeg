// Port of libavutil/eval.c and libavutil/sfc64.h (LGPL-2.1-or-later).
using System.Globalization;

namespace SharpFF.Util;

/// <summary>AVExpr: a parsed arithmetic expression with named constants. Not thread safe (st/ld variables).</summary>
public sealed class Expr
{
    private const int MaxDepth = 100, VarCount = 10;

    private enum Op : byte
    {
        Value, Const, Func0, Func1, Func2, Squish, Gauss, Ld, IsNan, IsInf, Mod, Max, Min, Eq, Gt, Gte, Lte, Lt, Pow, Mul, Div, Add,
        Last, St, While, Taylor, Root, Floor, Ceil, Trunc, Round, Sqrt, Not, Random, Hypot, Gcd, If, IfNot, Print, BitAnd, BitOr,
        Between, Clip, Atan2, Lerp, Sgn, RandomI,
    }

    private sealed class Node
    {
        public Op Op;
        public int Depth, Index;
        public double Value;
        public Func<double, double>? F1;
        public Func<double, double, double>? F2;
        public Node? A, B, C;
    }

    private struct Sfc64
    {
        public ulong A, B, C, Counter;

        public void Init(ulong seed, int rounds)
        {
            A = B = C = seed;
            Counter = 1;
            while (rounds-- > 0) Next();
        }

        public ulong Next()
        {
            ulong t = A + B + Counter++;
            A = B ^ (B >> 11);
            B = C + (C << 3);
            C = (C << 24 | C >> 40) + t;
            return t;
        }
    }

    private readonly Node _root;
    private readonly double[] _var = new double[VarCount];
    private readonly Sfc64[] _prng = new Sfc64[VarCount];

    private Expr(Node root) => _root = root;

    /// <summary>av_expr_parse.</summary>
    /// <param name="constNames">Names of the values passed to <see cref="Eval"/>, in the same order.</param>
    public static Expr Parse(string s, ReadOnlySpan<string> constNames = default, (string Name, Func<double, double> F)[]? funcs1 = null,
        (string Name, Func<double, double, double> F)[]? funcs2 = null)
    {
        var p = new Parser(string.Concat(s.Where(static c => c is not (' ' or '\f' or '\n' or '\r' or '\t' or '\v'))), constNames, funcs1 ?? [], funcs2 ?? []);
        var e = p.ParseExpr();
        if (!p.AtEnd) throw SharpFFException.InvalidArgument($"Invalid chars '{p.Rest}' at the end of expression '{s}'");
        if (!Verify(e)) throw SharpFFException.InvalidArgument($"wrong number of arguments in expression '{s}'");
        return new(e);
    }

    /// <summary>av_expr_parse_and_eval.</summary>
    public static double Evaluate(string s, ReadOnlySpan<string> constNames, ReadOnlySpan<double> values) => Parse(s, constNames).Eval(values);

    /// <summary>av_expr_eval.</summary>
    public double Eval(ReadOnlySpan<double> values = default) => Eval(_root, values);

    /// <summary>Forgets the variables and random numbers of earlier evaluations, as where C parses the expression again each time.</summary>
    public void Reset()
    {
        Array.Clear(_var);
        Array.Clear(_prng);
    }

    /// <summary>av_expr_parse_and_eval for an expression that is already parsed: starts with fresh variables and random numbers.</summary>
    public double EvalAfresh(ReadOnlySpan<double> values = default)
    {
        Reset();
        return Eval(values);
    }

    /// <summary>av_expr_count_vars: true if the constant is used anywhere.</summary>
    public bool UsesConstant(int index) => Uses(_root, index);
    private static bool Uses(Node? n, int index) => n is not null && (n.Op == Op.Const && n.Index == index || Uses(n.A, index) || Uses(n.B, index) || Uses(n.C, index));

    private static int ToIndex(double d) => double.IsNaN(d) ? 0 : (int)Math.Clamp(d, 0, VarCount - 1);

    private ulong NextRandom(double arg)
    {
        int idx = ToIndex(arg);
        ref var s = ref _prng[idx];
        if (s.Counter == 0) s.Init(double.IsNaN(_var[idx]) ? 0 : (ulong)_var[idx], 12);
        ulong r = s.Next();
        _var[idx] = r;
        return r;
    }

    private double Eval(Node e, ReadOnlySpan<double> v)
    {
        double k = e.Value;
        switch (e.Op)
        {
            case Op.Value: return k;
            case Op.Const: return k * v[e.Index];
            case Op.Func0 or Op.Func1: return k * e.F1!(Eval(e.A!, v));
            case Op.Func2: return k * e.F2!(Eval(e.A!, v), Eval(e.B!, v));
            case Op.Squish: return k / (1 + Math.Exp(4 * Eval(e.A!, v)));
            case Op.Gauss: { double d = Eval(e.A!, v); return k * Math.Exp(-d * d / 2) / Math.Sqrt(2 * Math.PI); }
            case Op.Ld: return k * _var[ToIndex(Eval(e.A!, v))];
            case Op.IsNan: return k * (double.IsNaN(Eval(e.A!, v)) ? 1 : 0);
            case Op.IsInf: return k * (double.IsInfinity(Eval(e.A!, v)) ? 1 : 0);
            case Op.Floor: return k * Math.Floor(Eval(e.A!, v));
            case Op.Ceil: return k * Math.Ceiling(Eval(e.A!, v));
            case Op.Trunc: return k * Math.Truncate(Eval(e.A!, v));
            case Op.Round: return k * Math.Round(Eval(e.A!, v), MidpointRounding.AwayFromZero);
            case Op.Sgn: { double d = Eval(e.A!, v); return k * ((d > 0 ? 1 : 0) - (d < 0 ? 1 : 0)); }
            case Op.Sqrt: return k * Math.Sqrt(Eval(e.A!, v));
            case Op.Not: return k * (Eval(e.A!, v) == 0 ? 1 : 0);
            case Op.If: return k * (Eval(e.A!, v) != 0 ? Eval(e.B!, v) : e.C is null ? 0 : Eval(e.C, v));
            case Op.IfNot: return k * (Eval(e.A!, v) == 0 ? Eval(e.B!, v) : e.C is null ? 0 : Eval(e.C, v));
            case Op.Clip:
            {
                double x = Eval(e.A!, v), min = Eval(e.B!, v), max = Eval(e.C!, v);
                return double.IsNaN(min) || double.IsNaN(max) || double.IsNaN(x) || min > max ? double.NaN : k * Math.Clamp(x, min, max);
            }
            case Op.Between: { double d = Eval(e.A!, v); return k * (d >= Eval(e.B!, v) && d <= Eval(e.C!, v) ? 1 : 0); }
            case Op.Lerp: { double v0 = Eval(e.A!, v), v1 = Eval(e.B!, v), f = Eval(e.C!, v); return k * (v0 + (v1 - v0) * f); }
            case Op.Print:
            {
                double x = Eval(e.A!, v);
                var level = e.B is null ? LogLevel.Info : Eval(e.B, v) switch { < 0 or double.NaN => LogLevel.Quiet, < 24 => LogLevel.Error, < 32 => LogLevel.Warning, < 40 => LogLevel.Info, < 48 => LogLevel.Verbose, _ => LogLevel.Debug };
                Log.Write(level, x.ToString("F6", CultureInfo.InvariantCulture));
                return k * x;
            }
            case Op.Random: return k * NextRandom(Eval(e.A!, v)) * (1.0 / ulong.MaxValue);
            case Op.RandomI: { double min = Eval(e.B!, v), max = Eval(e.C!, v); return k * (min + (max - min) * NextRandom(Eval(e.A!, v)) / ulong.MaxValue); }
            case Op.While:
            {
                double d = double.NaN;
                while (Eval(e.A!, v) != 0) d = Eval(e.B!, v);
                return k * d;
            }
            case Op.Taylor:
            {
                double t = 1, d = 0, x = Eval(e.B!, v);
                int id = e.C is null ? 0 : ToIndex(Eval(e.C, v));
                double var0 = _var[id];
                for (int i = 0; i < 1000; i++)
                {
                    double ld = d;
                    _var[id] = i;
                    double y = Eval(e.A!, v);
                    d += t * y;
                    if (ld == d && y != 0) break;
                    t *= x / (i + 1);
                }
                _var[id] = var0;
                return k * d;
            }
            case Op.Root: return k * FindRoot(e, v);
        }

        double a = Eval(e.A!, v), b = Eval(e.B!, v);
        switch (e.Op)
        {
            case Op.Mod: return k * (a - Math.Floor(b != 0 ? a / b : a * double.PositiveInfinity) * b);
            case Op.Gcd: return k * MathUtil.Gcd((long)a, (long)b);
            case Op.Max: return k * (a > b ? a : b);
            case Op.Min: return k * (a < b ? a : b);
            case Op.Eq: return k * (a == b ? 1 : 0);
            case Op.Gt: return k * (a > b ? 1 : 0);
            case Op.Gte: return k * (a >= b ? 1 : 0);
            case Op.Lt: return k * (a < b ? 1 : 0);
            case Op.Lte: return k * (a <= b ? 1 : 0);
            case Op.Pow: return k * Math.Pow(a, b);
            case Op.Mul: return k * (a * b);
            case Op.Div: return k * (b != 0 ? a / b : a * double.PositiveInfinity);
            case Op.Add: return k * (a + b);
            case Op.Last: return k * b;
            case Op.St:
                int idx = ToIndex(a);
                _prng[idx].Counter = 0;
                return k * (_var[idx] = b);
            case Op.Hypot: return k * double.Hypot(a, b);
            case Op.Atan2: return k * Math.Atan2(a, b);
            case Op.BitAnd: return double.IsNaN(a) || double.IsNaN(b) ? double.NaN : k * ((long)a & (long)b);
            case Op.BitOr: return double.IsNaN(a) || double.IsNaN(b) ? double.NaN : k * ((long)a | (long)b);
        }
        return double.NaN;
    }

    private double FindRoot(Node e, ReadOnlySpan<double> c)
    {
        double low = -1, high = -1, lowV = -double.MaxValue, highV = double.MaxValue, var0 = _var[0], xMax = Eval(e.B!, c);
        for (int i = -1; i < 1024; i++)
        {
            if (i < 255) _var[0] = ReverseBits((byte)i) * xMax / 255;
            else
            {
                _var[0] = xMax * Math.Pow(0.9, i - 255);
                if ((i & 1) != 0) _var[0] *= -1;
                if ((i & 2) != 0) _var[0] += low; else _var[0] += high;
            }
            double v = Eval(e.A!, c);
            if (v <= 0 && v > lowV) (low, lowV) = (_var[0], v);
            if (v >= 0 && v < highV) (high, highV) = (_var[0], v);
            if (low < 0 || high < 0) continue;
            for (int j = 0; j < 1000; j++)
            {
                _var[0] = (low + high) * 0.5;
                if (low == _var[0] || high == _var[0]) break;
                v = Eval(e.A!, c);
                if (v <= 0) low = _var[0];
                if (v >= 0) high = _var[0];
                if (double.IsNaN(v)) { low = high = v; break; }
            }
            break;
        }
        _var[0] = var0;
        return -lowV < highV ? low : high;
    }

    private static int ReverseBits(byte b) => (int)((b * 0x0202020202UL & 0x010884422010UL) % 1023);

    private static bool Verify(Node? e)
    {
        if (e is null) return false;
        return e.Op switch
        {
            Op.Value or Op.Const => true,
            Op.Func0 or Op.Func1 or Op.Squish or Op.Ld or Op.Gauss or Op.IsNan or Op.IsInf or Op.Floor or Op.Ceil or Op.Trunc or Op.Round
                or Op.Sqrt or Op.Not or Op.Random or Op.Sgn => Verify(e.A) && e.B is null,
            Op.Print => Verify(e.A) && (e.B is null || Verify(e.B)),
            Op.If or Op.IfNot or Op.Taylor => Verify(e.A) && Verify(e.B) && (e.C is null || Verify(e.C)),
            Op.Between or Op.Clip or Op.Lerp or Op.RandomI => Verify(e.A) && Verify(e.B) && Verify(e.C),
            _ => Verify(e.A) && Verify(e.B) && e.C is null,
        };
    }

    /// <summary>av_strtod: a number with optional SI/binary/dB suffix; <paramref name="length"/> is 0 when there is none.</summary>
    public static double ParseNumber(ReadOnlySpan<char> s, out int length)
    {
        double d;
        if (s.Length > 1 && s[0] == '0' && (s[1] | 0x20) == 'x')
        {
            length = 2;
            while (length < s.Length && char.IsAsciiHexDigit(s[length])) length++;
            if (length == 2) { length = 1; d = 0; }
            else d = ulong.TryParse(s[2..length], NumberStyles.HexNumber, null, out ulong u) ? u : ulong.MaxValue;
        }
        else d = Strtod(s, out length);
        if (length == 0) return d;
        var n = s[length..];
        if (n.StartsWith("dB")) { d = Math.Pow(2, 3.32192809488736234787 * (d / 20)); length += 2; }
        else if (!n.IsEmpty && SiExponent(n[0]) is var e and not 0)
        {
            if (n.Length > 1 && n[1] == 'i') { d *= BinPrefix(n[0], e); length += 2; }
            else { d *= double.Parse($"1e{e}", CultureInfo.InvariantCulture); length++; }
        }
        if (length < s.Length && s[length] == 'B') { d *= 8; length++; }
        return d;
    }

    private static int SiExponent(char c) => c switch
    {
        'y' => -24, 'z' => -21, 'a' => -18, 'f' => -15, 'p' => -12, 'n' => -9, 'u' => -6, 'm' => -3, 'c' => -2, 'd' => -1, 'h' => 2,
        'k' or 'K' => 3, 'M' => 6, 'G' => 9, 'T' => 12, 'P' => 15, 'E' => 18, 'Z' => 21, 'Y' => 24, _ => 0,
    };

    private static double BinPrefix(char c, int e) => c switch
    {
        'c' => 9.8431332023036951e-3, 'd' => 9.921256574801246e-2, 'h' => 1.0159366732596479e2, _ => Math.ScaleB(1, e / 3 * 10),
    };

    /// <summary>C strtod.</summary>
    public static double Strtod(ReadOnlySpan<char> s, out int length)
    {
        int blanks = 0;
        while (blanks < s.Length && s[blanks] is ' ' or >= '\t' and <= '\r') blanks++;
        if (blanks > 0)
        {
            double d = Strtod(s[blanks..], out length);
            if (length > 0) length += blanks;
            return d;
        }
        int i = 0;
        length = 0;
        if (i < s.Length && s[i] is '+' or '-') i++;
        bool neg = i > 0 && s[0] == '-';
        var t = s[i..];
        foreach (var w in (ReadOnlySpan<string>)["infinity", "inf", "nan"])
            if (t.StartsWith(w, StringComparison.OrdinalIgnoreCase))
            {
                length = i + w.Length;
                double x = w == "nan" ? double.NaN : double.PositiveInfinity;
                return neg ? -x : x;
            }
        if (t.Length > 2 && t[0] == '0' && (t[1] | 0x20) == 'x' && HexFloat(t, out int n) is var h && n > 0)
        {
            length = i + n;
            return neg ? -h : h;
        }
        int digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; digits++; }
        if (i < s.Length && s[i] == '.')
        {
            int j = i + 1;
            while (j < s.Length && char.IsAsciiDigit(s[j])) { j++; digits++; }
            if (digits > 0) i = j;
        }
        if (digits == 0) return 0;
        if (i < s.Length && (s[i] | 0x20) == 'e')
        {
            int j = i + 1;
            if (j < s.Length && s[j] is '+' or '-') j++;
            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
                i = j;
            }
        }
        length = i;
        return double.Parse(s[..i], NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>"0x1.8p3", at most 15 significant digits are exact.</summary>
    private static double HexFloat(ReadOnlySpan<char> s, out int length)
    {
        double v = 0;
        int i = 2, digits = 0, exponent = 0;
        length = 0;
        for (bool point = false; i < s.Length; i++)
        {
            if (s[i] == '.' && !point) point = true;
            else if (char.IsAsciiHexDigit(s[i]))
            {
                v = v * 16 + Convert.ToInt32(s[i].ToString(), 16);
                digits++;
                if (point) exponent -= 4;
            }
            else break;
        }
        if (digits == 0) return 0;
        if (i < s.Length && (s[i] | 0x20) == 'p')
        {
            int j = i + 1;
            bool neg = j < s.Length && s[j] == '-';
            if (j < s.Length && s[j] is '+' or '-') j++;
            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                int e = 0;
                for (; j < s.Length && char.IsAsciiDigit(s[j]); j++) e = Math.Min(e * 10 + s[j] - '0', 100000);
                exponent += neg ? -e : e;
                i = j;
            }
        }
        length = i;
        return Math.ScaleB(v, exponent);
    }

    private ref struct Parser(string text, ReadOnlySpan<string> consts, (string Name, Func<double, double> F)[] f1, (string Name, Func<double, double, double> F)[] f2)
    {
        private readonly string _s = text;
        private readonly ReadOnlySpan<string> _consts = consts;
        private int _pos, _stack = 100;

        public readonly bool AtEnd => _pos >= _s.Length;
        public readonly ReadOnlySpan<char> Rest => _s.AsSpan(_pos);
        private readonly char Cur => _pos < _s.Length ? _s[_pos] : '\0';

        /// <summary>strmatch: the length of the identifier at the current position must equal the name's.</summary>
        private readonly ReadOnlySpan<char> Identifier()
        {
            int e = _pos;
            while (e < _s.Length && (char.IsAsciiLetterOrDigit(_s[e]) || _s[e] == '_')) e++;
            return _s.AsSpan(_pos, e - _pos);
        }

        private static Node Make(Op op, double value, Node a, Node b)
        {
            int depth = Math.Max(a.Depth, b.Depth) + 1;
            if (depth > MaxDepth) throw SharpFFException.InvalidArgument("expression is too complex");
            return new() { Op = op, Value = value, A = a, B = b, Depth = depth };
        }

        public Node ParseExpr()
        {
            if (_stack <= 0) throw SharpFFException.InvalidArgument("expression is nested too deeply");
            _stack--;
            var e = ParseSub();
            while (Cur == ';')
            {
                _pos++;
                e = Make(Op.Last, 1, e, ParseSub());
            }
            _stack++;
            return e;
        }

        private Node ParseSub()
        {
            var e = ParseTerm();
            while (Cur is '+' or '-') e = Make(Op.Add, 1, e, ParseTerm());
            return e;
        }

        private Node ParseTerm()
        {
            var e = ParseFactor();
            while (Cur is '*' or '/')
            {
                var op = _s[_pos++] == '*' ? Op.Mul : Op.Div;
                e = Make(op, 1, e, ParseFactor());
            }
            return e;
        }

        private Node ParseFactor()
        {
            var e = ParseDb(out int sign);
            while (Cur == '^')
            {
                _pos++;
                var r = ParseDb(out int sign2);
                e = Make(Op.Pow, 1, e, r);
                r.Value *= sign2 | 1;
            }
            e.Value *= sign | 1;
            return e;
        }

        private Node ParseDb(out int sign)
        {
            sign = 0;
            if (Cur == '-')
            {
                Strtod(Rest, out int n);
                if (n > 0 && Rest[n..].StartsWith("dB")) return ParsePrimary();
            }
            sign = (Cur == '+' ? 1 : 0) - (Cur == '-' ? 1 : 0);
            if (sign != 0) _pos++;
            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            int start = _pos;
            double value = ParseNumber(Rest, out int len);
            if (len > 0)
            {
                _pos += len;
                return new() { Op = Op.Value, Value = value };
            }
            var id = Identifier();
            for (int i = 0; i < _consts.Length; i++)
                if (id.SequenceEqual(_consts[i]))
                {
                    _pos += id.Length;
                    return new() { Op = Op.Const, Value = 1, Index = i };
                }
            double? named = id switch { "E" => Math.E, "PI" => Math.PI, "PHI" => 1.61803398874989484820, "QP2LAMBDA" => 118, _ => null };
            if (named is { } c)
            {
                _pos += id.Length;
                return new() { Op = Op.Value, Value = c };
            }
            int paren = _s.IndexOf('(', _pos);
            if (paren < 0) throw SharpFFException.InvalidArgument($"Undefined constant or missing '(' in '{_s[start..]}'");
            _pos = paren + 1;
            if (paren == start)
            {
                var inner = ParseExpr();
                Close(start);
                return inner;
            }
            var d = new Node { Value = 1, A = ParseExpr() };
            if (Cur == ',') { _pos++; d.B = Parameter(); }
            if (Cur == ',') { _pos++; d.C = Parameter(); }
            Close(start);
            d.Depth = Math.Max(d.A.Depth, Math.Max(d.B?.Depth ?? 0, d.C?.Depth ?? 0)) + 1;
            if (d.Depth > MaxDepth) throw SharpFFException.InvalidArgument("expression is too complex");
            d.Op = Op.Func0;
            switch (id)
            {
                case "sinh": d.F1 = Math.Sinh; break;
                case "cosh": d.F1 = Math.Cosh; break;
                case "tanh": d.F1 = Math.Tanh; break;
                case "sin": d.F1 = Math.Sin; break;
                case "cos": d.F1 = Math.Cos; break;
                case "tan": d.F1 = Math.Tan; break;
                case "atan": d.F1 = Math.Atan; break;
                case "asin": d.F1 = Math.Asin; break;
                case "acos": d.F1 = Math.Acos; break;
                case "exp": d.F1 = Math.Exp; break;
                case "log": d.F1 = Math.Log; break;
                case "abs": d.F1 = Math.Abs; break;
                case "time": d.F1 = static _ => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds; break;
                case "squish": d.Op = Op.Squish; break;
                case "gauss": d.Op = Op.Gauss; break;
                case "mod": d.Op = Op.Mod; break;
                case "max": d.Op = Op.Max; break;
                case "min": d.Op = Op.Min; break;
                case "eq": d.Op = Op.Eq; break;
                case "gte": d.Op = Op.Gte; break;
                case "gt": d.Op = Op.Gt; break;
                case "lte": d.Op = Op.Lte; break;
                case "lt": d.Op = Op.Lt; break;
                case "ld": d.Op = Op.Ld; break;
                case "isnan": d.Op = Op.IsNan; break;
                case "isinf": d.Op = Op.IsInf; break;
                case "st": d.Op = Op.St; break;
                case "while": d.Op = Op.While; break;
                case "taylor": d.Op = Op.Taylor; break;
                case "root": d.Op = Op.Root; break;
                case "floor": d.Op = Op.Floor; break;
                case "ceil": d.Op = Op.Ceil; break;
                case "trunc": d.Op = Op.Trunc; break;
                case "round": d.Op = Op.Round; break;
                case "sqrt": d.Op = Op.Sqrt; break;
                case "not": d.Op = Op.Not; break;
                case "pow": d.Op = Op.Pow; break;
                case "print": d.Op = Op.Print; break;
                case "random": d.Op = Op.Random; break;
                case "randomi": d.Op = Op.RandomI; break;
                case "hypot": d.Op = Op.Hypot; break;
                case "gcd": d.Op = Op.Gcd; break;
                case "if": d.Op = Op.If; break;
                case "ifnot": d.Op = Op.IfNot; break;
                case "bitand": d.Op = Op.BitAnd; break;
                case "bitor": d.Op = Op.BitOr; break;
                case "between": d.Op = Op.Between; break;
                case "clip": d.Op = Op.Clip; break;
                case "atan2": d.Op = Op.Atan2; break;
                case "lerp": d.Op = Op.Lerp; break;
                case "sgn": d.Op = Op.Sgn; break;
                default:
                    foreach (var (name, f) in f1) if (id.SequenceEqual(name)) { d.Op = Op.Func1; d.F1 = f; return d; }
                    foreach (var (name, f) in f2) if (id.SequenceEqual(name)) { d.Op = Op.Func2; d.F2 = f; return d; }
                    throw SharpFFException.InvalidArgument($"Unknown function in '{_s[start..]}'");
            }
            return d;
        }

        /// <summary>C ignores errors in the second and third parameter: an empty one counts as missing.</summary>
        private Node? Parameter() => Cur == ')' && !Rest.Contains('(') ? null : ParseExpr();

        private void Close(int start)
        {
            if (Cur != ')') throw SharpFFException.InvalidArgument($"Missing ')' or too many args in '{_s[start..]}'");
            _pos++;
        }
    }
}
