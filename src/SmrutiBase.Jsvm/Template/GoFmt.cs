using System.Globalization;
using System.Numerics;
using System.Text;

namespace SmrutiBase.Jsvm.Template;

/// <summary>
/// Go's fmt (print.go, format.go) over template values: Sprint, Sprintln and Sprintf with Go's verbs, flags, widths,
/// precisions, argument indexes and its %!verb(...) error forms. Arguments are <c>any</c> values: an interface's
/// content, invalid for nil.
/// </summary>
internal sealed class GoFmt
{
    const string LDigits = "0123456789abcdefx";
    const string UDigits = "0123456789ABCDEFX";

    readonly StringBuilder _buf = new();
    readonly IGoHostResolver? _hosts;
    bool _widPresent, _precPresent, _minus, _plus, _sharp, _space, _zero, _plusV, _sharpV;
    int _wid, _prec;
    bool _reordered, _goodArgNum, _erroring;

    GoFmt(IGoHostResolver? hosts) => _hosts = hosts;

    public static string Sprint(GoValue[] a, IGoHostResolver? hosts)
    {
        var p = new GoFmt(hosts);
        p.DoPrint(a);
        return p._buf.ToString();
    }

    public static string Sprintln(GoValue[] a, IGoHostResolver? hosts)
    {
        var p = new GoFmt(hosts);
        for (var i = 0; i < a.Length; i++)
        {
            if (i > 0) p._buf.Append(' ');
            p.PrintArg(a[i], 'v');
        }
        p._buf.Append('\n');
        return p._buf.ToString();
    }

    public static string Sprintf(string format, GoValue[] a, IGoHostResolver? hosts)
    {
        var p = new GoFmt(hosts);
        p.DoPrintf(format, a);
        return p._buf.ToString();
    }

    void ClearFlags()
    {
        _widPresent = _precPresent = _minus = _plus = _sharp = _space = _zero = _plusV = _sharpV = false;
        _wid = _prec = 0;
    }

    void DoPrint(GoValue[] a)
    {
        var prevString = false;
        for (var i = 0; i < a.Length; i++)
        {
            var arg = a[i];
            var isString = arg.IsValid && arg.Kind == GoKind.String;
            if (i > 0 && !isString && !prevString) _buf.Append(' ');
            PrintArg(arg, 'v');
            prevString = isString;
        }
    }

    // ---- padding (format.go) ----

    void WritePadding(int n)
    {
        if (n <= 0) return;
        _buf.Append(_zero && !_minus ? '0' : ' ', n);
    }

    void PadString(string s)
    {
        if (!_widPresent || _wid == 0)
        {
            _buf.Append(s);
            return;
        }
        var width = _wid - RuneCount(s);
        if (!_minus)
        {
            WritePadding(width);
            _buf.Append(s);
        }
        else
        {
            _buf.Append(s);
            WritePadding(width);
        }
    }

    static int RuneCount(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            n++;
        }
        return n;
    }

    void FmtBoolean(bool v) => PadString(v ? "true" : "false");

    void FmtUnicode(ulong u)
    {
        var prec = 4;
        if (_precPresent && _prec > 4) prec = _prec;
        var sb = new StringBuilder();
        var hex = new StringBuilder();
        var x = u;
        do
        {
            hex.Insert(0, UDigits[(int)(x & 0xF)]);
            prec--;
            x >>= 4;
        } while (x > 0);
        while (prec > 0)
        {
            hex.Insert(0, '0');
            prec--;
        }
        sb.Append("U+").Append(hex);
        if (_sharp && u <= 0x10FFFF && GoQuote.IsPrint((int)u)) sb.Append(" '").Append(char.ConvertFromUtf32((int)u)).Append('\'');
        var oldZero = _zero;
        _zero = false;
        PadString(sb.ToString());
        _zero = oldZero;
    }

    void FmtInteger(ulong u, int @base, bool isSigned, char verb, string digits)
    {
        var negative = isSigned && (long)u < 0;
        if (negative) u = (ulong)(-(long)u);
        var prec = 0;
        if (_precPresent)
        {
            prec = _prec;
            if (prec == 0 && u == 0)
            {
                var oz = _zero;
                _zero = false;
                WritePadding(_wid);
                _zero = oz;
                return;
            }
        }
        else if (_zero && !_minus && _widPresent)
        {
            prec = _wid;
            if (negative || _plus || _space) prec--;
        }
        var chars = new List<char>(24);
        switch (@base)
        {
            case 10:
                while (u >= 10)
                {
                    var next = u / 10;
                    chars.Add((char)('0' + (int)(u - next * 10)));
                    u = next;
                }
                break;
            case 16:
                while (u >= 16)
                {
                    chars.Add(digits[(int)(u & 0xF)]);
                    u >>= 4;
                }
                break;
            case 8:
                while (u >= 8)
                {
                    chars.Add((char)('0' + (int)(u & 7)));
                    u >>= 3;
                }
                break;
            case 2:
                while (u >= 2)
                {
                    chars.Add((char)('0' + (int)(u & 1)));
                    u >>= 1;
                }
                break;
        }
        chars.Add(digits[(int)u]);
        while (prec > chars.Count) chars.Add('0');
        if (_sharp)
        {
            switch (@base)
            {
                case 2:
                    chars.Add('b');
                    chars.Add('0');
                    break;
                case 8:
                    if (chars[^1] != '0') chars.Add('0');
                    break;
                case 16:
                    chars.Add(digits[16]);
                    chars.Add('0');
                    break;
            }
        }
        if (verb == 'O')
        {
            chars.Add('o');
            chars.Add('0');
        }
        if (negative) chars.Add('-');
        else if (_plus) chars.Add('+');
        else if (_space) chars.Add(' ');
        chars.Reverse();
        var oldZero = _zero;
        _zero = false;
        PadString(new string(chars.ToArray()));
        _zero = oldZero;
    }

    string TruncateString(string s)
    {
        if (!_precPresent) return s;
        var n = _prec;
        for (var i = 0; i < s.Length; i++)
        {
            n--;
            if (n < 0) return s[..i];
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
        }
        return s;
    }

    void FmtS(string s) => PadString(TruncateString(s));

    void FmtSbx(byte[] b, string digits)
    {
        var length = b.Length;
        if (_precPresent && _prec < length) length = _prec;
        var width = 2 * length;
        if (width > 0)
        {
            if (_space)
            {
                if (_sharp) width *= 2;
                width += length - 1;
            }
            else if (_sharp) width += 2;
        }
        else
        {
            if (_widPresent) WritePadding(_wid);
            return;
        }
        if (_widPresent && _wid > width && !_minus) WritePadding(_wid - width);
        if (_sharp) _buf.Append('0').Append(digits[16]);
        for (var i = 0; i < length; i++)
        {
            if (_space && i > 0)
            {
                _buf.Append(' ');
                if (_sharp) _buf.Append('0').Append(digits[16]);
            }
            _buf.Append(digits[b[i] >> 4]).Append(digits[b[i] & 0xF]);
        }
        if (_widPresent && _wid > width && _minus) WritePadding(_wid - width);
    }

    void FmtQ(string s)
    {
        s = TruncateString(s);
        if (_sharp && GoQuote.CanBackquote(s))
        {
            PadString("`" + s + "`");
            return;
        }
        PadString(_plus ? GoQuote.QuoteToAscii(s) : GoQuote.Quote(s));
    }

    void FmtC(ulong c) => PadString(c > 0x10FFFF || c is >= 0xD800 and <= 0xDFFF ? "\uFFFD" : char.ConvertFromUtf32((int)c));

    void FmtQc(ulong c)
    {
        var r = c > 0x10FFFF ? 0xFFFD : (int)c;
        PadString(GoQuote.QuoteRune(r, _plus));
    }

    void FmtFloat(double v, int size, char verb, int prec)
    {
        if (_precPresent) prec = _prec;
        var s = GoStrconv.FormatFloat(v, verb, prec, size);
        var num = new StringBuilder(s.Length + 1);
        if (s[0] is '-' or '+') num.Append(s);
        else num.Append('+').Append(s);
        if (_space && num[0] == '+' && !_plus) num[0] = ' ';
        if (num[1] is 'I' or 'N')
        {
            var oz = _zero;
            _zero = false;
            if (num[1] == 'N' && !_space && !_plus) num.Remove(0, 1);
            PadString(num.ToString());
            _zero = oz;
            return;
        }
        if (_sharp && verb != 'b')
        {
            var digits = 0;
            if (verb is 'v' or 'g' or 'G' or 'x')
            {
                digits = prec;
                if (digits == -1) digits = 6;
            }
            var tail = "";
            var hasDecimalPoint = false;
            var sawNonzeroDigit = false;
            for (var i = 1; i < num.Length; i++)
            {
                var c = num[i];
                if (c == '.') hasDecimalPoint = true;
                else if (c is 'p' or 'P' || (c is 'e' or 'E' && verb is not ('x' or 'X')))
                {
                    tail = num.ToString(i, num.Length - i);
                    num.Length = i;
                    break;
                }
                else
                {
                    if (c != '0') sawNonzeroDigit = true;
                    if (sawNonzeroDigit) digits--;
                }
            }
            if (!hasDecimalPoint)
            {
                if (num.Length == 2 && num[1] == '0') digits--;
                num.Append('.');
            }
            while (digits > 0)
            {
                num.Append('0');
                digits--;
            }
            num.Append(tail);
        }
        if (_plus || num[0] != '+')
        {
            if (_zero && !_minus && _widPresent && _wid > num.Length)
            {
                _buf.Append(num[0]);
                WritePadding(_wid - num.Length);
                _buf.Append(num, 1, num.Length - 1);
                return;
            }
            PadString(num.ToString());
            return;
        }
        PadString(num.ToString(1, num.Length - 1));
    }

    // ---- print.go ----

    void BadVerb(GoValue arg, char verb)
    {
        _erroring = true;
        _buf.Append("%!").Append(verb).Append('(');
        if (arg.IsValid)
        {
            _buf.Append(arg.Type!.Name).Append('=');
            PrintArg(arg, 'v');
        }
        else _buf.Append("<nil>");
        _buf.Append(')');
        _erroring = false;
    }

    void FmtBool(GoValue arg, bool v, char verb)
    {
        if (verb is 't' or 'v') FmtBoolean(v);
        else BadVerb(arg, verb);
    }

    void Fmt0x64(ulong v, bool leading0x)
    {
        var sharp = _sharp;
        _sharp = leading0x;
        FmtInteger(v, 16, false, 'v', LDigits);
        _sharp = sharp;
    }

    void FmtIntegerVerb(GoValue arg, ulong v, bool isSigned, char verb)
    {
        switch (verb)
        {
            case 'v':
                if (_sharpV && !isSigned) Fmt0x64(v, true);
                else FmtInteger(v, 10, isSigned, verb, LDigits);
                break;
            case 'd': FmtInteger(v, 10, isSigned, verb, LDigits); break;
            case 'b': FmtInteger(v, 2, isSigned, verb, LDigits); break;
            case 'o' or 'O': FmtInteger(v, 8, isSigned, verb, LDigits); break;
            case 'x': FmtInteger(v, 16, isSigned, verb, LDigits); break;
            case 'X': FmtInteger(v, 16, isSigned, verb, UDigits); break;
            case 'c': FmtC(v); break;
            case 'q': FmtQc(v); break;
            case 'U': FmtUnicode(v); break;
            default: BadVerb(arg, verb); break;
        }
    }

    void FmtFloatVerb(GoValue arg, double v, int size, char verb)
    {
        switch (verb)
        {
            case 'v': FmtFloat(v, size, 'g', -1); break;
            case 'b' or 'g' or 'G' or 'x' or 'X': FmtFloat(v, size, verb, -1); break;
            case 'f' or 'e' or 'E': FmtFloat(v, size, verb, 6); break;
            case 'F': FmtFloat(v, size, 'f', 6); break;
            default: BadVerb(arg, verb); break;
        }
    }

    void FmtComplexVerb(GoValue arg, Complex v, int size, char verb)
    {
        if (verb is 'v' or 'b' or 'g' or 'G' or 'x' or 'X' or 'f' or 'F' or 'e' or 'E')
        {
            var oldPlus = _plus;
            _buf.Append('(');
            FmtFloatVerb(arg, v.Real, size / 2, verb);
            _plus = true;
            FmtFloatVerb(arg, v.Imaginary, size / 2, verb);
            _buf.Append("i)");
            _plus = oldPlus;
        }
        else BadVerb(arg, verb);
    }

    void FmtString(GoValue arg, string v, char verb)
    {
        switch (verb)
        {
            case 'v':
                if (_sharpV) FmtQ(v);
                else FmtS(v);
                break;
            case 's': FmtS(v); break;
            case 'x': FmtSbx(Encoding.UTF8.GetBytes(v), LDigits); break;
            case 'X': FmtSbx(Encoding.UTF8.GetBytes(v), UDigits); break;
            case 'q': FmtQ(v); break;
            default: BadVerb(arg, verb); break;
        }
    }

    void FmtBytes(byte[] v, char verb, string typeString)
    {
        switch (verb)
        {
            case 'v' or 'd':
                if (_sharpV)
                {
                    _buf.Append(typeString).Append('{');
                    for (var i = 0; i < v.Length; i++)
                    {
                        if (i > 0) _buf.Append(", ");
                        Fmt0x64(v[i], true);
                    }
                    _buf.Append('}');
                }
                else
                {
                    _buf.Append('[');
                    for (var i = 0; i < v.Length; i++)
                    {
                        if (i > 0) _buf.Append(' ');
                        FmtInteger(v[i], 10, false, verb, LDigits);
                    }
                    _buf.Append(']');
                }
                break;
            case 's': PadString(TruncateString(GoUtf8.Decode(v))); break;
            case 'x': FmtSbx(v, LDigits); break;
            case 'X': FmtSbx(v, UDigits); break;
            case 'q': FmtQ(GoUtf8.Decode(v)); break;
            default:
                // printValue of the []byte: a list of uint8 with the verb
                _buf.Append('[');
                for (var i = 0; i < v.Length; i++)
                {
                    if (i > 0) _buf.Append(' ');
                    FmtIntegerVerb(GoValue.Of(GoTType.Uint8, (ulong)v[i]), v[i], false, verb);
                }
                _buf.Append(']');
                break;
        }
    }

    // A func, map, slice or host pointer has an address in Go; a template's values have none to show, so %p and %v
    // of a func print a stable stand-in (known difference: Go prints the real address).
    void FmtPointer(GoValue value, char verb)
    {
        if (value.Kind is not (GoKind.Chan or GoKind.Func or GoKind.Map or GoKind.Pointer or GoKind.Slice or GoKind.UnsafePointer))
        {
            BadVerb(value, verb);
            return;
        }
        ulong u = value.Data is null ? 0UL : 0xc000010000UL;
        switch (verb)
        {
            case 'v':
                if (_sharpV)
                {
                    _buf.Append('(').Append(value.Type!.Name).Append(")(");
                    if (u == 0) _buf.Append("nil");
                    else Fmt0x64(u, true);
                    _buf.Append(')');
                }
                else if (u == 0) PadString("<nil>");
                else Fmt0x64(u, !_sharp);
                break;
            case 'p': Fmt0x64(u, !_sharp); break;
            case 'b' or 'o' or 'd' or 'x' or 'X': FmtIntegerVerb(value, u, false, verb); break;
            default: BadVerb(value, verb); break;
        }
    }

    bool HandleMethods(GoValue arg, char verb)
    {
        if (_erroring) return false;
        if (verb == 'w')
        {
            BadVerb(arg, verb);
            return true;
        }
        if (_sharpV)
        {
            if (arg.Data is not GoTime syntax || arg.Type != GoTType.Time) return false;
            FmtS(syntax.GoStringText()); // fmt.GoStringer
            return true;
        }
        if (verb is not ('v' or 's' or 'x' or 'X' or 'q')) return false;
        string? text = null;
        if (arg.Data is GoTime t && arg.Type == GoTType.Time) text = t.ToString();
        else if (arg.Type?.StringOf is { } stringOf) text = stringOf(arg);
        else if (arg.Data is GoErrorValue e) text = e.Message;
        else if (arg.Kind is GoKind.Pointer or GoKind.Struct && arg.Data is { } host && arg.Type != GoTType.ReflectValue && _hosts is not null)
            text = _hosts.Text(host);
        if (text is null) return false;
        FmtString(arg, text, verb);
        return true;
    }

    void PrintArg(GoValue arg, char verb)
    {
        if (!arg.IsValid)
        {
            if (verb is 'T' or 'v') PadString("<nil>");
            else BadVerb(arg, verb);
            return;
        }
        if (verb == 'T')
        {
            FmtS(arg.Type!.Name);
            return;
        }
        if (verb == 'p')
        {
            FmtPointer(arg, 'p');
            return;
        }
        if (arg.Type == GoTType.Bytes && arg.Data is byte[] bytes)
        {
            FmtBytes(bytes, verb, "[]byte");
            return;
        }
        if (!HandleMethods(arg, verb)) PrintValue(arg, verb, 0);
    }

    static readonly GoTType s_uint64 = new("uint64", GoKind.Uint64), s_location = new("*time.Location", GoKind.Pointer);

    void PrintValue(GoValue value, char verb, int depth)
    {
        if (depth > 0 && value.IsValid && HandleMethods(value, verb)) return;
        if (depth > 0 && !QuickJs.JsVm.HasHostStackRoom()) throw new GoCallError("fmt: value nested too deeply to print");
        switch (value.Kind)
        {
            case GoKind.Invalid:
                if (depth == 0) _buf.Append("<invalid reflect.Value>");
                else if (verb == 'v') _buf.Append("<nil>");
                else BadVerb(value, verb);
                break;
            case GoKind.Bool:
                FmtBool(value, value.Bool, verb);
                break;
            case GoKind.Int or GoKind.Int8 or GoKind.Int16 or GoKind.Int32 or GoKind.Int64:
                FmtIntegerVerb(value, (ulong)value.Int, true, verb);
                break;
            case GoKind.Uint or GoKind.Uint8 or GoKind.Uint16 or GoKind.Uint32 or GoKind.Uint64 or GoKind.Uintptr:
                FmtIntegerVerb(value, value.Uint, false, verb);
                break;
            case GoKind.Float32:
                FmtFloatVerb(value, value.Float, 32, verb);
                break;
            case GoKind.Float64:
                FmtFloatVerb(value, value.Float, 64, verb);
                break;
            case GoKind.Complex64:
                FmtComplexVerb(value, value.Complex, 64, verb);
                break;
            case GoKind.Complex128:
                FmtComplexVerb(value, value.Complex, 128, verb);
                break;
            case GoKind.String:
                FmtString(value, value.Str, verb);
                break;
            case GoKind.Map:
                if (_sharpV)
                {
                    _buf.Append(value.Type!.Name);
                    if (value.Data is null)
                    {
                        _buf.Append("(nil)");
                        return;
                    }
                    _buf.Append('{');
                }
                else _buf.Append("map[");
                var first = true;
                foreach (var k in value.SortedKeys())
                {
                    if (!first) _buf.Append(_sharpV ? ", " : " ");
                    first = false;
                    PrintValue(GoValue.FromString(k), verb, depth + 1);
                    _buf.Append(':');
                    PrintValue(value.MapIndex(k), verb, depth + 1);
                }
                _buf.Append(_sharpV ? '}' : ']');
                break;
            case GoKind.Struct:
                if (_sharpV) _buf.Append(value.Type!.Name);
                _buf.Append('{');
                if (value.Data is GoTime time)
                {
                    // time.Time's own fields: wall (the nanoseconds), ext (the seconds since the year 1) and loc (nil for UTC)
                    PrintValue(GoValue.Of(s_uint64, (ulong)time.Instant.Nsec), verb, depth + 1);
                    _buf.Append(' ');
                    PrintValue(GoValue.Of(GoTType.Int64, time.Instant.Sec - GoInstant.ZeroSec), verb, depth + 1);
                    _buf.Append(' ');
                    PrintValue(GoValue.Of(s_location, time.Loc.IsUtc ? null : time.Loc), verb, depth + 1);
                }
                _buf.Append('}');
                break;
            case GoKind.Interface:
            {
                var inner = value.Elem();
                if (!inner.IsValid)
                {
                    if (_sharpV) _buf.Append(value.Type!.Name).Append("(nil)");
                    else _buf.Append("<nil>");
                }
                else PrintValue(inner, verb, depth + 1);
                break;
            }
            case GoKind.Array or GoKind.Slice:
                if (verb is 's' or 'q' or 'x' or 'X' && value.Type!.Elem?.Kind == GoKind.Uint8)
                {
                    var bytes = value.Data as byte[] ?? new byte[value.Len];
                    if (value.Data is not byte[]) for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)value.Index(i).Uint;
                    FmtBytes(bytes, verb, value.Type.Name);
                    return;
                }
                if (_sharpV)
                {
                    _buf.Append(value.Type!.Name);
                    if (value.Kind == GoKind.Slice && value.Data is null)
                    {
                        _buf.Append("(nil)");
                        return;
                    }
                    _buf.Append('{');
                    for (var i = 0; i < value.Len; i++)
                    {
                        if (i > 0) _buf.Append(", ");
                        PrintValue(value.Index(i), verb, depth + 1);
                    }
                    _buf.Append('}');
                }
                else
                {
                    _buf.Append('[');
                    for (var i = 0; i < value.Len; i++)
                    {
                        if (i > 0) _buf.Append(' ');
                        PrintValue(value.Index(i), verb, depth + 1);
                    }
                    _buf.Append(']');
                }
                break;
            case GoKind.Pointer:
                // a host object: Go would print &{...} of its fields; SmrutiBase prints the type (known difference)
                if (depth == 0 && value.Data is not null && verb == 'v' && !_sharpV)
                {
                    _buf.Append("&{").Append(value.Type!.Name.TrimStart('*')).Append('}');
                    return;
                }
                FmtPointer(value, verb);
                break;
            case GoKind.Chan or GoKind.Func or GoKind.UnsafePointer:
                FmtPointer(value, verb);
                break;
            default:
                _buf.Append('?').Append(value.Type!.Name).Append('?');
                break;
        }
    }

    // ---- Printf ----

    static bool TooLarge(int x) => x is > 1_000_000 or < -1_000_000;

    static (int Num, bool IsNum, int NewI) ParseNum(string s, int start, int end)
    {
        if (start >= end) return (0, false, end);
        var num = 0;
        var isnum = false;
        var i = start;
        for (; i < end && s[i] is >= '0' and <= '9'; i++)
        {
            if (TooLarge(num)) return (0, false, end);
            num = num * 10 + (s[i] - '0');
            isnum = true;
        }
        return (num, isnum, i);
    }

    static (int Num, bool IsInt, int NewArgNum) IntFromArg(GoValue[] a, int argNum)
    {
        var num = 0;
        var isInt = false;
        var newArgNum = argNum;
        if (argNum < a.Length)
        {
            var v = a[argNum];
            if (v.Type is { IsInt: true })
            {
                var n = v.Int;
                if (n is >= int.MinValue and <= int.MaxValue)
                {
                    num = (int)n;
                    isInt = true;
                }
            }
            else if (v.Type is { IsUint: true })
            {
                var n = v.Uint;
                if (n <= int.MaxValue)
                {
                    num = (int)n;
                    isInt = true;
                }
            }
            newArgNum = argNum + 1;
            if (TooLarge(num))
            {
                num = 0;
                isInt = false;
            }
        }
        return (num, isInt, newArgNum);
    }

    static (int Index, int Wid, bool Ok) ParseArgNumber(string format)
    {
        if (format.Length < 3) return (0, 1, false);
        for (var i = 1; i < format.Length; i++)
        {
            if (format[i] != ']') continue;
            var (width, ok, newi) = ParseNum(format, 1, i);
            if (!ok || newi != i) return (0, i + 1, false);
            return (width - 1, i + 1, true);
        }
        return (0, 1, false);
    }

    (int ArgNum, int I, bool Found) ArgNumber(int argNum, string format, int i, int numArgs)
    {
        if (format.Length <= i || format[i] != '[') return (argNum, i, false);
        _reordered = true;
        var (index, wid, ok) = ParseArgNumber(format[i..]);
        if (ok && 0 <= index && index < numArgs) return (index, i + wid, true);
        _goodArgNum = false;
        return (argNum, i + wid, ok);
    }

    void DoPrintf(string format, GoValue[] a)
    {
        var end = format.Length;
        var argNum = 0;
        var afterIndex = false;
        _reordered = false;
        var i = 0;
        while (i < end)
        {
            _goodArgNum = true;
            var lasti = i;
            while (i < end && format[i] != '%') i++;
            if (i > lasti) _buf.Append(format, lasti, i - lasti);
            if (i >= end) break;
            i++;
            ClearFlags();
            var simple = false;
            for (; i < end; i++)
            {
                var c = format[i];
                if (c == '#') _sharp = true;
                else if (c == '0') _zero = true;
                else if (c == '+') _plus = true;
                else if (c == '-') _minus = true;
                else if (c == ' ') _space = true;
                else
                {
                    if (c is >= 'a' and <= 'z' && argNum < a.Length)
                    {
                        if (c is 'v' or 'w')
                        {
                            _sharpV = _sharp;
                            _sharp = false;
                            _plusV = _plus;
                            _plus = false;
                        }
                        PrintArg(a[argNum], c);
                        argNum++;
                        i++;
                        simple = true;
                    }
                    break;
                }
            }
            if (simple) continue;
            (argNum, i, afterIndex) = ArgNumber(argNum, format, i, a.Length);
            if (i < end && format[i] == '*')
            {
                i++;
                (_wid, _widPresent, argNum) = IntFromArg(a, argNum);
                if (!_widPresent) _buf.Append("%!(BADWIDTH)");
                if (_wid < 0)
                {
                    _wid = -_wid;
                    _minus = true;
                    _zero = false;
                }
                afterIndex = false;
            }
            else
            {
                (_wid, _widPresent, i) = ParseNum(format, i, end);
                if (afterIndex && _widPresent) _goodArgNum = false;
            }
            if (i + 1 < end && format[i] == '.')
            {
                i++;
                if (afterIndex) _goodArgNum = false;
                (argNum, i, afterIndex) = ArgNumber(argNum, format, i, a.Length);
                if (i < end && format[i] == '*')
                {
                    i++;
                    (_prec, _precPresent, argNum) = IntFromArg(a, argNum);
                    if (_prec < 0)
                    {
                        _prec = 0;
                        _precPresent = false;
                    }
                    if (!_precPresent) _buf.Append("%!(BADPREC)");
                    afterIndex = false;
                }
                else
                {
                    (_prec, _precPresent, i) = ParseNum(format, i, end);
                    if (!_precPresent)
                    {
                        _prec = 0;
                        _precPresent = true;
                    }
                }
            }
            if (!afterIndex) (argNum, i, afterIndex) = ArgNumber(argNum, format, i, a.Length);
            if (i >= end)
            {
                _buf.Append("%!(NOVERB)");
                break;
            }
            var verbRune = GoQuote.RuneAt(format, i, out var size);
            i += size;
            var verb = verbRune > 0xFFFF ? '\uFFFD' : (char)verbRune;
            if (verb == '%') _buf.Append('%');
            else if (!_goodArgNum) _buf.Append("%!").Append(char.ConvertFromUtf32(verbRune)).Append("(BADINDEX)");
            else if (argNum >= a.Length) _buf.Append("%!").Append(char.ConvertFromUtf32(verbRune)).Append("(MISSING)");
            else
            {
                if (verb is 'v' or 'w')
                {
                    _sharpV = _sharp;
                    _sharp = false;
                    _plusV = _plus;
                    _plus = false;
                }
                PrintArg(a[argNum], verb);
                argNum++;
            }
        }
        if (!_reordered && argNum < a.Length)
        {
            ClearFlags();
            _buf.Append("%!(EXTRA ");
            for (var k = argNum; k < a.Length; k++)
            {
                if (k > argNum) _buf.Append(", ");
                var arg = a[k];
                if (!arg.IsValid) _buf.Append("<nil>");
                else
                {
                    _buf.Append(arg.Type!.Name).Append('=');
                    PrintArg(arg, 'v');
                }
            }
            _buf.Append(')');
        }
    }
}

/// <summary>A Go error value a template can print (an error a func returned, kept as a value).</summary>
internal sealed class GoErrorValue(string message)
{
    public string Message { get; } = message;
}

/// <summary>strconv.FormatFloat: Go's 'e', 'f', 'g', 'b' and 'x' forms, exactly rounded (half to even on the exact value).</summary>
internal static class GoStrconv
{
    // strconv's fmtX (%x: -0x1.yyyyyyyyp±ddd)
    static string FmtX(double v, char fmt, int prec, int bitSize)
    {
        ulong mant;
        int exp, mantBits;
        if (bitSize == 32)
        {
            var bits = BitConverter.SingleToUInt32Bits((float)v);
            (mantBits, exp, mant) = (23, (int)(bits >> 23) & 0xFF, bits & ((1u << 23) - 1));
            if (exp == 0) exp++;
            else mant |= 1UL << 23;
            exp -= 127;
        }
        else
        {
            var bits = BitConverter.DoubleToUInt64Bits(v);
            (mantBits, exp, mant) = (52, (int)(bits >> 52) & 0x7FF, bits & ((1UL << 52) - 1));
            if (exp == 0) exp++;
            else mant |= 1UL << 52;
            exp -= 1023;
        }
        if (mant == 0) exp = 0;
        // the leading 1, if any, at bit 1<<60
        mant <<= 60 - mantBits;
        while (mant != 0 && (mant & (1UL << 60)) == 0)
        {
            mant <<= 1;
            exp--;
        }
        if (prec is >= 0 and < 15)
        {
            var shift = prec * 4;
            var extra = (mant << shift) & ((1UL << 60) - 1);
            mant >>= 60 - shift;
            if ((extra | (mant & 1)) > 1UL << 59) mant++;
            mant <<= 60 - shift;
            if ((mant & (1UL << 61)) != 0)
            {
                mant >>= 1;
                exp++;
            }
        }
        var hex = fmt == 'X' ? "0123456789ABCDEF" : "0123456789abcdef";
        var sb = new StringBuilder(double.IsNegative(v) ? "-0" : "0").Append(fmt).Append((char)('0' + ((mant >> 60) & 1)));
        mant <<= 4;
        if (prec < 0 ? mant != 0 : prec > 0) sb.Append('.');
        for (var i = 0; prec < 0 ? mant != 0 : i < prec; i++)
        {
            sb.Append(hex[(int)(mant >> 60) & 15]);
            mant <<= 4;
        }
        return sb.Append(fmt == 'X' ? 'P' : 'p').Append(exp < 0 ? '-' : '+').Append(Math.Abs(exp).ToString("D2", CultureInfo.InvariantCulture)).ToString();
    }

    public static string FormatFloat(double v, char fmt, int prec, int bitSize)
    {
        if (double.IsNaN(v)) return "NaN";
        if (double.IsPositiveInfinity(v)) return "+Inf";
        if (double.IsNegativeInfinity(v)) return "-Inf";
        var neg = double.IsNegative(v);
        if (fmt == 'b') return FmtB(v, bitSize);
        if (fmt is 'x' or 'X') return FmtX(v, fmt, prec, bitSize);
        var shortest = prec < 0;
        string d; // digits without leading or trailing zeros
        int dp;
        if (v == 0)
        {
            d = "";
            dp = 0;
        }
        else if (shortest)
        {
            (d, dp) = bitSize == 32 ? ShortestDigits(((float)Math.Abs(v)).ToString("R", CultureInfo.InvariantCulture)) : ShortestDigits(Math.Abs(v).ToString("R", CultureInfo.InvariantCulture));
        }
        else
        {
            (d, dp) = ExactDigits(Math.Abs(v));
            switch (fmt)
            {
                case 'e' or 'E': (d, dp) = Round(d, dp, prec + 1); break;
                case 'f': (d, dp) = Round(d, dp, dp + prec); break;
                case 'g' or 'G':
                    if (prec == 0) prec = 1;
                    (d, dp) = Round(d, dp, prec);
                    break;
            }
        }
        if (shortest)
        {
            prec = fmt switch
            {
                'e' or 'E' => Math.Max(d.Length - 1, 0),
                'f' => Math.Max(d.Length - dp, 0),
                _ => d.Length,
            };
        }
        var sb = new StringBuilder(32);
        switch (fmt)
        {
            case 'e' or 'E':
                FmtE(sb, neg, d, dp, prec, fmt);
                break;
            case 'f':
                FmtF(sb, neg, d, dp, prec);
                break;
            case 'g' or 'G':
            {
                var eprec = prec;
                if (eprec > d.Length && d.Length >= dp) eprec = d.Length;
                if (shortest) eprec = 6;
                var exp = dp - 1;
                if (exp < -4 || exp >= eprec)
                {
                    if (prec > d.Length) prec = d.Length;
                    FmtE(sb, neg, d, dp, prec - 1, fmt == 'g' ? 'e' : 'E');
                }
                else
                {
                    if (prec > dp) prec = d.Length;
                    FmtF(sb, neg, d, dp, Math.Max(prec - dp, 0));
                }
                break;
            }
            default:
                sb.Append('%').Append(fmt);
                break;
        }
        return sb.ToString();
    }

    static string FmtB(double v, int bitSize)
    {
        var bits = BitConverter.DoubleToUInt64Bits(v);
        var neg = (bits >> 63) != 0;
        var exp = (int)(bits >> 52) & 0x7FF;
        var mant = bits & ((1UL << 52) - 1);
        if (exp == 0) exp++;
        else mant |= 1UL << 52;
        exp += -1023 - 52;
        var sb = new StringBuilder();
        if (neg) sb.Append('-');
        sb.Append(mant.ToString(CultureInfo.InvariantCulture)).Append('p');
        if (exp >= 0) sb.Append('+');
        sb.Append(exp.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    static (string Digits, int Dp) ShortestDigits(string r)
    {
        var mantissa = r;
        var exp = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            mantissa = r[..e];
            exp = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var frac = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var all = intPart + frac;
        var dp = intPart.Length + exp;
        var lead = 0;
        while (lead < all.Length && all[lead] == '0') lead++;
        all = all[lead..];
        dp -= lead;
        all = all.TrimEnd('0');
        return (all, dp);
    }

    // The exact decimal expansion of a positive finite double.
    static (string Digits, int Dp) ExactDigits(double v)
    {
        var bits = BitConverter.DoubleToUInt64Bits(v);
        var exp = (int)(bits >> 52) & 0x7FF;
        var mant = bits & ((1UL << 52) - 1);
        if (exp == 0) exp = 1;
        else mant |= 1UL << 52;
        exp -= 1023 + 52;
        string digits;
        int dp;
        if (exp >= 0)
        {
            digits = (new BigInteger(mant) << exp).ToString(CultureInfo.InvariantCulture);
            dp = digits.Length;
        }
        else
        {
            digits = (new BigInteger(mant) * BigInteger.Pow(5, -exp)).ToString(CultureInfo.InvariantCulture);
            dp = digits.Length + exp;
        }
        var trimmed = digits.TrimEnd('0');
        var lead = 0;
        while (lead < trimmed.Length && trimmed[lead] == '0') lead++;
        return (trimmed[lead..], dp - lead);
    }

    // decimal.Round: to nd digits, half to even on the exact value.
    static (string Digits, int Dp) Round(string d, int dp, int nd)
    {
        if (nd < 0 || nd >= d.Length) return (d, dp);
        bool up;
        if (d[nd] == '5' && nd + 1 == d.Length) up = nd > 0 && (d[nd - 1] - '0') % 2 == 1;
        else up = d[nd] >= '5';
        if (!up) return (d[..nd].TrimEnd('0'), dp);
        var chars = d[..nd].ToCharArray();
        var i = nd - 1;
        for (; i >= 0; i--)
        {
            if (chars[i] < '9')
            {
                chars[i]++;
                return (new string(chars, 0, i + 1), dp);
            }
        }
        return ("1", dp + 1);
    }

    static void FmtE(StringBuilder sb, bool neg, string d, int dp, int prec, char fmt)
    {
        if (neg) sb.Append('-');
        sb.Append(d.Length != 0 ? d[0] : '0');
        if (prec > 0)
        {
            sb.Append('.');
            var i = 1;
            var m = Math.Min(d.Length, prec + 1);
            if (i < m)
            {
                sb.Append(d, i, m - i);
                i = m;
            }
            for (; i <= prec; i++) sb.Append('0');
        }
        sb.Append(fmt);
        var exp = dp - 1;
        if (d.Length == 0) exp = 0;
        char ch;
        if (exp < 0)
        {
            ch = '-';
            exp = -exp;
        }
        else ch = '+';
        sb.Append(ch);
        if (exp < 10) sb.Append('0').Append((char)('0' + exp));
        else if (exp < 100) sb.Append((char)('0' + exp / 10)).Append((char)('0' + exp % 10));
        else sb.Append((char)('0' + exp / 100)).Append((char)('0' + exp / 10 % 10)).Append((char)('0' + exp % 10));
    }

    static void FmtF(StringBuilder sb, bool neg, string d, int dp, int prec)
    {
        if (neg) sb.Append('-');
        if (dp > 0)
        {
            var m = Math.Min(d.Length, dp);
            sb.Append(d, 0, m);
            for (; m < dp; m++) sb.Append('0');
        }
        else sb.Append('0');
        if (prec > 0)
        {
            sb.Append('.');
            for (var i = 1; i <= prec; i++)
            {
                var j = dp + i - 1;
                sb.Append(j >= 0 && j < d.Length ? d[j] : '0');
            }
        }
    }
}
