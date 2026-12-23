namespace PX86.Grpc;

// Breakpoint conditions and log values: C-like operators over registers (by id or alias), numbers
// (42, 0x10000, 0b101) and memory (u8 u16 u32 u64 s8 s16 s32, as u32[0x1234] on the CPU's bus or
// u32[space:0x1234]). A watch adds its access: address, size and write. Loosest first: || && | ^ &,
// == !=, < <= > >=, << >>, + -, * / %, then unary - ! ~ and parentheses. Values are 64-bit signed;
// comparisons and logical operators give 0 or 1, and || and && read nothing they do not need.
internal sealed class Expression
{
    // What names and memory read from; both throw FormatException when there is nothing to read.
    internal interface IValues
    {
        long Name(string name);
        ulong Load(string space, ulong address, int size);
    }

    private readonly Func<IValues, long> value;
    internal readonly List<string> Names = new(), Spaces = new();
    private readonly string text;
    private int at;

    internal Expression(string source)
    {
        text = source;
        value = Binary(0);
        SkipSpace();
        if (at < text.Length) throw new FormatException($"unexpected '{text[at..]}' at {at}");
    }

    internal long Evaluate(IValues values) => value(values);

    private static readonly string[][] Levels =
        [["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<=", ">=", "<", ">"], ["<<", ">>"], ["+", "-"], ["*", "/", "%"]];

    private void SkipSpace() { while (at < text.Length && char.IsWhiteSpace(text[at])) at++; }

    private bool Eat(string token)
    {
        SkipSpace();
        if (string.CompareOrdinal(text, at, token, 0, token.Length) != 0) return false;
        at += token.Length;
        return true;
    }

    private FormatException Error(string what) => new(at < text.Length ? $"{what} at {at}" : $"{what} at the end");

    private Func<IValues, long> Binary(int level)
    {
        if (level == Levels.Length) return Unary();
        var left = Binary(level + 1);
        while (Operator(level) is string op)
        {
            var a = left;
            var b = Binary(level + 1);
            left = op switch
            {
                "||" => v => a(v) != 0 || b(v) != 0 ? 1 : 0,
                "&&" => v => a(v) != 0 && b(v) != 0 ? 1 : 0,
                "|" => v => a(v) | b(v),
                "^" => v => a(v) ^ b(v),
                "&" => v => a(v) & b(v),
                "==" => v => a(v) == b(v) ? 1 : 0,
                "!=" => v => a(v) != b(v) ? 1 : 0,
                "<=" => v => a(v) <= b(v) ? 1 : 0,
                ">=" => v => a(v) >= b(v) ? 1 : 0,
                "<" => v => a(v) < b(v) ? 1 : 0,
                ">" => v => a(v) > b(v) ? 1 : 0,
                "<<" => v => Shift(a(v), b(v), left: true),
                ">>" => v => Shift(a(v), b(v), left: false),
                "+" => v => unchecked(a(v) + b(v)),
                "-" => v => unchecked(a(v) - b(v)),
                "*" => v => unchecked(a(v) * b(v)),
                _ => v => Divide(a(v), b(v), op == "%")
            };
        }
        return left;
    }

    // The level's operator that comes next: never the first half of a longer one (| of ||, < of <<).
    private string? Operator(int level)
    {
        SkipSpace();
        foreach (string token in Levels[level])
        {
            if (string.CompareOrdinal(text, at, token, 0, token.Length) != 0) continue;
            if (token.Length == 1 && at + 1 < text.Length &&
                (token[0] is '|' or '&' or '<' or '>' && text[at + 1] == token[0] || token[0] is '<' or '>' && text[at + 1] == '=')) continue;
            at += token.Length;
            return token;
        }
        return null;
    }

    private static long Shift(long a, long by, bool left) => (ulong)by >= 64 ? 0 : left ? a << (int)by : (long)((ulong)a >> (int)by);

    private static long Divide(long a, long b, bool remainder)
    {
        if (b == 0) throw new FormatException("division by zero");
        if (b == -1) return remainder ? 0 : unchecked(-a);
        return remainder ? a % b : a / b;
    }

    private Func<IValues, long> Unary()
    {
        if (Eat("-")) { var a = Unary(); return v => unchecked(-a(v)); }
        if (Eat("!")) { var a = Unary(); return v => a(v) == 0 ? 1 : 0; }
        if (Eat("~")) { var a = Unary(); return v => ~a(v); }
        if (Eat("("))
        {
            var inner = Binary(0);
            if (!Eat(")")) throw Error("expected ')'");
            return inner;
        }
        SkipSpace();
        int start = at;
        while (at < text.Length && (char.IsAsciiLetterOrDigit(text[at]) || text[at] is '_' or '\'')) at++;
        string word = text[start..at].ToLowerInvariant();
        if (word.Length == 0) throw Error("expected a value");
        if (char.IsAsciiDigit(word[0]))
        {
            long number = Number(word);
            return _ => number;
        }
        int size = word switch { "u8" or "s8" => 1, "u16" or "s16" => 2, "u32" or "s32" => 4, "u64" => 8, _ => 0 };
        if (size == 0 || !Eat("["))
        {
            Names.Add(word);
            return v => v.Name(word);
        }
        string space = SpaceName();
        var address = Binary(0);
        if (!Eat("]")) throw Error("expected ']'");
        int unused = word[0] == 's' ? 64 - size * 8 : 0;
        return v => (long)(v.Load(space, (ulong)address(v), size) << unused) >> unused;
    }

    // A "space:" prefix inside a load's brackets ("" for none: the CPU's own bus).
    private string SpaceName()
    {
        SkipSpace();
        int end = at;
        while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '-' or '_')) end++;
        int colon = end;
        while (colon < text.Length && char.IsWhiteSpace(text[colon])) colon++;
        if (end == at || colon >= text.Length || text[colon] != ':') return "";
        string space = text[at..end].ToLowerInvariant();
        at = colon + 1;
        Spaces.Add(space);
        return space;
    }

    private static long Number(string word)
    {
        string digits = word.Replace("_", "");
        try
        {
            return digits.StartsWith("0x") ? (long)Convert.ToUInt64(digits[2..], 16)
                : digits.StartsWith("0b") ? (long)Convert.ToUInt64(digits[2..], 2) : (long)ulong.Parse(digits);
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            throw new FormatException($"bad number '{word}'");
        }
    }
}

// A log message: text with {expression} placeholders, each shown in hex ({?} when it cannot be read).
internal sealed class LogFormat
{
    private readonly List<(string Text, Expression? Value)> parts = new();
    internal IEnumerable<Expression> Values => parts.Where(p => p.Value != null).Select(p => p.Value!);

    internal LogFormat(string format)
    {
        int at = 0;
        while (at < format.Length)
        {
            int open = format.IndexOf('{', at), close = open < 0 ? -1 : format.IndexOf('}', open);
            if (close < 0) break;
            parts.Add((format[at..open], new Expression(format[(open + 1)..close])));
            at = close + 1;
        }
        if (at < format.Length) parts.Add((format[at..], null));
    }

    internal string Text(Expression.IValues values)
    {
        var text = new System.Text.StringBuilder();
        foreach (var (literal, value) in parts)
        {
            text.Append(literal);
            if (value == null) continue;
            try
            {
                long number = value.Evaluate(values);
                text.Append(number < 0 ? $"-0x{unchecked(0UL - (ulong)number):X}" : $"0x{number:X}");
            }
            catch (FormatException) { text.Append("{?}"); }
        }
        return text.ToString();
    }
}
